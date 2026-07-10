# Memory Design

This note specifies the memory contract and records implementation status: one
lossless semantic history, an authoritative genesis baseline, a model-curated
product memory set, and exact derived reads. Only exact history reachability is
a substrate invariant; curation and pinning are Galatea product policy.

## Principle

The model is stateless and the context window is finite. Therefore:

- deleted experience cannot be recovered by the model,
- semantic history is the lossless experience,
- the current memory set must be rebuildable from the authoritative genesis
  baseline plus journaled edits,
- reads must return real content or honest emptiness,
- the runtime must not summarize or rank importance on the model's behalf.

## Shape

| layer | role |
|---|---|
| genesis baseline | authoritative SQLite copy of the constitution and optional initial profile, with source and digests |
| semantic history | append-only `Input`, `Reply`, and `ToolResolved` events; the agent's experience |
| operational records | attempts, authority/catalog revisions, provider artifacts, delivery, and runtime failure; not agent experience |
| current memory set | a map of legible files under `memory/`, derived from the optional genesis profile plus journaled memory tools; each entry may be pinned into every frame |
| projected messages | model-facing view derived from semantic events and their recorded frontiers |
| recent window | bounded tail assembled for the next model call |
| search index | deferred derived index; never source of truth |

The file set is the current memory projection. SQLite holds genesis, semantic
history, and the product memory edit evidence. A correction rewrites the current item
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
tools so the authority store remains authoritative.

## Recall

`recall` is exact and transparent:

- current memory set by default,
- `scope:history` for memory-edit calls and transcript history,
- filters by id, keyword query, time range, limit, and, for `scope:history`, kind
  or source,
- current-memory records ordered by id, with exclusive `afterId` and
  `nextAfterId` cursors for a bounded full traversal,
- history records ordered by descending semantic sequence, with their sequence
  included in every result,
- an exclusive `beforeSeq` cursor and `nextBeforeSeq` continuation; filters apply
  before the limit, so repeating the same query with the returned cursor reaches
  every matching record without gaps or duplicates,
- blob-bearing records retain a selector made from semantic sequence and part
  index; exact follow-up recall returns that image or bounded blob content with
  offset continuation rather than replacing it with a summary,
- readable provider artifacts are recalled separately by reply sequence with
  their complete view-lineage binding and provenance; they are operational
  artifacts, not semantic reply content,
- honest empty result when nothing matches.

Under `scope:history`, each semantic event projects to one or more attributed
records, and `source` names its origin. These are what a `kind:` / `source:`
filter matches:

| kind | semantic event | source |
|---|---|---|
| `heard` | an idempotently accepted input | the authenticated ingress principal |
| `said` | the model's own reply text | `I` |
| `called` | a tool call the model made (text is its args) | the tool name |
| `noted` | a tool result | the tool name |

Operational attempt failure, process lifecycle, authority, and delivery records
are available through status/owner diagnostics, not history recall as agent
experience.

Semantic `search` is deferred. Do not add a speculative embedding port without
the tool and backend. If added, it must be local by default, derived from the
semantic history, watermark its semantic offset, scan when behind, and rebuild
when corrupt.

## Overflow

Near the context budget, the runtime may append an idempotent substrate `Input`
with a stable `InputId` and trusted substrate principal. The model may answer
with a checkpoint as plain reply text: a synthesis of the current working
context.

The runtime does not create or identify checkpoint content. It only trims old
verbatim from the prompt view, not from semantic history, and a trimmed view
carries a mechanical elision mark. That mark is mandatory prompt metadata, not
ordinary recent history, so it is not the first item lost when the ordinary tail
fills the budget.

The checkpoint is:

- a normal `Reply` event,
- model-authored,
- not a tool call,
- not a runtime summary,
- not a template unless the seed asks for one.

A checkpoint reply follows normal cadence: with no tool calls and no input newer
than its observed frontier, it rests. A mid-task checkpoint therefore carries
its continuation in the same reply through tool calls or an optional armed
`wake` product tool.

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
message is stored whole behind a content handle and receives a bounded
projection. If mandatory material still cannot fit, assembly returns `Overflow`
and the runtime pauses without creating semantic history. The working context is
not separately furnished; recent messages and any model-authored checkpoint
carry it.

`spawn` children have separate genesis, semantic history, and memory sets.
Parent memory is not implicitly shared.
