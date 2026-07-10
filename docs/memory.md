# Memory Design

This note records the current memory model: one lossless event log, a
model-curated current memory set, and exact derived reads.

## Principle

The model is stateless and the context window is finite. Therefore:

- deleted experience cannot be recovered by the model,
- the ledger is the lossless source,
- the current memory set must be rebuildable from journaled edits,
- reads must return real content or honest emptiness,
- the runtime must not summarize or rank importance on the model's behalf.

## Shape

| layer | role |
|---|---|
| ledger | append-only event log; every event and every memory-editing tool call |
| current memory set | a journaled map of legible files under `memory/`, each entry optionally pinned into every frame, authored through memory tools |
| projected messages | model-facing view derived from ledger events |
| recent window | bounded tail assembled for the next model call |
| search index | deferred derived index; never source of truth |

The file set is the current memory set. The ledger is the edit history. A correction
rewrites the current item through a journaled call; the old value remains reachable
through history.

## Tools

- `remember`: append or update a memory entry. An optional `id` upserts in
  place; an optional `pin` furnishes the entry into every model call's frame
  (omitted keeps the entry's current pin). An omitted id is content-addressed —
  identical content yields the identical id — so a redriven call is an
  idempotent upsert. Explicit ids are opaque memory keys,
  not path fragments; accepted ids use only letters, digits, `_`, and `-`, with
  a bounded length. The reserved id `profile` is the pinned standing self-entry
  whenever it exists; `pin:false` can unpin only non-profile entries.
- `retire`: remove a current curated item (its pin goes with it).
- `recall`: read current memory items or raw history by exact filters.

Raw fs access cannot edit the store or `memory/`; curation goes through memory
tools so the ledger remains authoritative.

## Recall

`recall` is exact and transparent:

- current memory set by default,
- `scope:history` for memory-edit calls and transcript history,
- filters by id, keyword query, time range, limit, and, for `scope:history`, kind
  or source,
- honest empty result when nothing matches.

Under `scope:history`, each ledger event projects to one model-facing `kind`, and
`source` names its origin. These are the model-facing names for the ledger's
`Event` cases, and are what a `kind:` / `source:` filter matches:

| kind | ledger event | source |
|---|---|---|
| `heard` | an input that reached the loop | the sender (person, peer, or clock) |
| `said` | the model's own reply text | `I` |
| `called` | a tool call the model made (text is its args) | the tool name |
| `noted` | a tool result | the tool name |
| `marked` | a runtime lifecycle fact (process start, active model identity) | `substrate` |
| `model_error` | a model call that returned no honest answer | `-` |

Semantic `search` is deferred. Do not add a speculative embedding port without
the tool and backend. If added, it must be local by default, derived from the
ledger, watermark its ledger offset, scan when behind, and rebuild when corrupt.

## Overflow

When the view nears the context budget, current code emits a substrate
`Input` signal. The model may answer with a checkpoint as plain reply text:
a synthesis of the current working context.

The runtime does not create or identify checkpoint content. It only trims old
verbatim from the prompt view, not from the ledger, and a trimmed view carries
a mechanical elision mark. That mark is mandatory prompt metadata, not ordinary
recent history, so it is not the first item lost when the ordinary tail fills
the budget.

The checkpoint is:

- a normal `Reply` event,
- model-authored,
- not a tool call,
- not a runtime summary,
- not a template unless the seed asks for one.

A checkpoint reply follows normal cadence: with no tool calls, it rests. A
mid-task checkpoint therefore carries its continuation in the same reply — tool
calls beside the checkpoint text, or an armed `wake`.

Microcompaction of bulky old tool output is deferred and should be cache-gated.

## Furnishing

The standing frame furnishes every pinned entry, so a new or resumed model call
receives its standing facts without depending on a first recall. The model
decides what is pinned; the frame is never trimmed. Only the recent tail
shrinks to fit the budget, and a call whose frame cannot fit even beside the
newest message returns an honest `ModelError` — the runtime never ranks pinned
entries to drop one. The working context is not separately furnished; recent
messages and any model-authored checkpoint carry it.

`spawn` children have a separate ledger and memory set. Parent memory is not
implicitly shared.

## Implemented

- Memory edit calls are journaled.
- `recall scope:history` surfaces memory-edit content.
- `FileMemory.foldEdits` / `reconcile` rebuild missing or corrupt curated files
  at boot by replaying journaled edits; only the genesis-seeded profile predates
  the journal until its first edit, so it alone is not rebuildable before then.
- Corrupt profile state surfaces as a notice instead of silent emptiness.
- No side-channel runtime summarization is implemented.
- Near-overflow substrate signaling is implemented and rate-limited.
- Overflow still has the mechanical floor: trim oldest whole messages by recency,
  lossless underneath.
- A trimmed view carries a mechanical elision mark.
- Entries carry a model-controlled pin; pinned entries are furnished into
  every frame.

## Deferred

- Semantic `search`.
- Search/index watermarks and rebuild policy.
- Mid-run surfacing for non-profile memory-file corruption.
- Snapshot/watermark optimization to avoid replaying memory edits from genesis
  forever.
