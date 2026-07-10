# Memory Design

This note specifies the memory contract and records implementation status: one
lossless event log, an authoritative genesis baseline, a model-curated current
memory set, and exact derived reads.

## Principle

The model is stateless and the context window is finite. Therefore:

- deleted experience cannot be recovered by the model,
- the ledger is the lossless history,
- the current memory set must be rebuildable from the authoritative genesis
  baseline plus journaled edits,
- reads must return real content or honest emptiness,
- the runtime must not summarize or rank importance on the model's behalf.

## Shape

| layer | role |
|---|---|
| genesis baseline | authoritative SQLite copy of the constitution and optional initial profile, with source and digests |
| ledger | append-only event log; every event and every memory-editing tool call |
| current memory set | a map of legible files under `memory/`, derived from the optional genesis profile plus journaled memory tools; each entry may be pinned into every frame |
| projected messages | model-facing view derived from ledger events |
| recent window | bounded tail assembled for the next model call |
| search index | deferred derived index; never source of truth |

The file set is the current memory projection. SQLite holds the genesis baseline
and the ledger is the edit history. A correction rewrites the current item
through a journaled call; the old value remains reachable through history.

## Tools

- `remember`: append or update a memory entry. An optional `id` upserts in
  place; an optional `pin` furnishes the entry into every model call's frame
  (omitted keeps the entry's current pin). An omitted id is content-addressed —
  identical content yields the identical id — so a redriven call is an
  idempotent upsert. Explicit ids are opaque memory keys,
  not path fragments; accepted ids use only letters, digits, `_`, and `-`, with
  a bounded length. The reserved id `profile` is the pinned standing self-entry
  whenever it exists; `pin:false` can unpin only non-profile entries. Any memory
  edit whose resulting entry is pinned is refused before commit if it would
  violate `FrameFit`.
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
- current-memory records ordered by id, with exclusive `afterId` and
  `nextAfterId` cursors for a bounded full traversal,
- history records ordered by descending ledger sequence, with their sequence
  included in every result,
- an exclusive `beforeSeq` cursor and `nextBeforeSeq` continuation; filters apply
  before the limit, so repeating the same query with the returned cursor reaches
  every matching record without gaps or duplicates,
- blob-bearing records retain a selector made from ledger sequence and part
  index; exact follow-up recall returns that image or bounded blob content with
  offset continuation rather than replacing it with a summary,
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
decides what is pinned; the frame is never trimmed or ranked. The mechanical
`FrameFit` invariant reserves a minimal repair turn and is checked before
genesis, provider activation, catalog changes, and every edit to a resulting
pinned entry. A change that would make the standing frame unschedulable is
refused without changing memory.
Only the recent tail shrinks to fit the budget. A single oversized newest
message may still produce an honest `ModelError`, but a later bounded input can
proceed because the standing frame remains valid. The working context is not
separately furnished; recent messages and any model-authored checkpoint carry
it.

`spawn` children have a separate ledger and memory set. Parent memory is not
implicitly shared.

## Implemented

- Memory edit calls are journaled.
- `recall scope:history` surfaces memory-edit content.
- Missing or corrupt curated files are rebuilt by replaying journaled edits;
  a genesis profile that predates its first edit is currently detected rather
  than silently treated as empty.
- No side-channel runtime summarization is implemented.
- Near-overflow substrate signaling is implemented and rate-limited.
- Overflow still has the mechanical floor: trim oldest whole messages by recency,
  lossless underneath.
- A trimmed view carries a mechanical elision mark.
- Entries carry a model-controlled pin; pinned entries are furnished into
  every frame.

## Contract Alignment Required

- Store the exact constitution and optional initial profile authoritatively at
  genesis so every seed projection is rebuildable and verifiable.
- Apply the `FrameFit` admission rule described above to genesis, pinned-entry
  changes, tool catalog changes, and model-window changes.
- Add stable sequence cursors and exact blob retrieval to `recall` so repeated
  bounded reads can reach every matching record.

## Deferred

- Semantic `search`.
- Search/index watermarks and rebuild policy.
- Mid-run surfacing for non-profile memory-file corruption.
- Snapshot/watermark optimization to avoid replaying memory edits from genesis
  forever.
