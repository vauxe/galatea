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
| current memory set | an in-memory map folded from the optional genesis profile plus successful journaled memory edits; each entry may be pinned into every frame |
| projected messages | model-facing view derived from semantic events and their recorded frontiers |
| recent window | bounded tail assembled for the next model call |
| search index | deferred derived index; never source of truth |

SQLite genesis and semantic history determine the current memory set. Files under
`memory/` are repaired human-readable projections only; deleting, corrupting, or
editing one cannot change the live frame or recall view. A correction goes
through a journaled tool call; the old value remains reachable through history.
The call records intent; only its successful `ToolResolved` advances the current
set, using the terminal event's commit timestamp. The live map and files are
derived after that semantic commit and are rebuilt from the same fold on restart.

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

The current build exposes no project-owned raw filesystem tool. Curation goes
through memory tools so every accepted change has semantic evidence; an
owner-mounted MCP adapter is separate external reach.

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
- blob-bearing records retain semantic sequence and part indexes plus their
  content-addressed image/blob handle; `scope:blob` returns that image or bounded
  text content with `nextOffset` continuation rather than replacing it with a
  summary,
- readable provider artifacts are recalled separately by reply sequence with
  their complete view-lineage binding and provenance; they are operational
  artifacts, not semantic reply content,
- honest empty result when nothing matches.

Under `scope:history`, each semantic event projects to one or more attributed
records, including an explicit record for an empty input, reply, or returned
result. `source` names its origin. These are what a `kind:` / `source:`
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

The runtime trims only the projected recent tail, never semantic history. A
trimmed view carries mandatory mechanical elision metadata and exact `recall`
coordinates. The runtime creates no summary or checkpoint event. Every input,
model response, and tool result is tested as an actual candidate frame before
commit. Content that does not fit is stored behind typed content-addressed blobs;
the loop then admits the largest preview that satisfies the real frame predicate.
Structured content uses one typed composite blob and one handle, so the minimal
view is bounded independently of the number of original parts. Mixed model
responses retain calls between bounded text-run markers backed by one exact
ordered-response blob. There is no fixed per-message threshold.

## Furnishing

The standing frame furnishes every pinned entry, so a new or resumed model call
receives its standing facts without depending on a first recall. The model
decides what is pinned; the frame is never trimmed or ranked. The mechanical
`FrameFit` invariant reserves a minimal repair turn and is checked before
genesis, provider activation, catalog changes, and every edit to a resulting
pinned entry. A change that would make the standing frame unschedulable is
refused without changing memory.
Only the recent tail shrinks to fit the budget. A multi-tool reply reserves room
for a minimal result for every accepted call; each real result is admitted while
preserving that closed-group invariant. If even a handle-only candidate cannot
fit, the operation stops without committing fabricated semantic history. The
working context is not separately furnished; recent messages carry it.

For a successful memory edit, the terminal result is also admitted against the
prospective pinned frame and the complete current candidate group. The live map
advances only after that exact `ToolResolved` commits; a fixed standing-frame
reserve is not used as a substitute for this check.

Blob addresses cover media type and bytes together; image handles also carry the
derived byte length. Memory admission and provider rendering resolve the entire
tuple through the verified store before use. Missing, corrupt, relabeled, or
resized handles fail rather than changing what a recorded frame digest means.

`spawn` children have separate genesis, semantic history, and memory sets.
Parent memory is not implicitly shared.
