# Memory Design

This note specifies the target contract for App-owned memory and recall. Current
implementation status is listed only in [README.md](../README.md#current-status).
Only exact history reachability is a substrate invariant; curation and pinning
are application policy.

## Principle

The model is stateless and the context window is finite. Therefore:

- anything omitted from a bounded frame must remain reachable from authoritative
  history,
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
| current memory set | an App-owned map folded from the optional genesis profile plus successful journaled memory edits; pinned entries form standing material supplied to Core |
| projected messages | append-order model-facing view derived from closed semantic groups |
| recent window | bounded tail assembled for the next model call |
| search index | deferred derived index; never source of truth |

SQLite genesis and semantic history determine the current memory set. Files under
`memory/` are repaired human-readable projections only; deleting, corrupting, or
editing one cannot change the live frame or recall view. A correction goes
through a journaled tool call; the old value remains reachable through history.
The call records intent. The current set advances only when the matching
`Returned` result contains a validated memory receipt binding the call id and
edit digest, using the terminal event's commit timestamp. The live map and files
are derived after that semantic commit and are rebuilt from the same fold on
restart. This receipt is an App memory contract; it does not add another Core
outcome variant or treat arbitrary adapter completion as domain success.

## Tools

- `remember`: append or update a memory entry. An optional `id` upserts in
  place; an optional `pin` furnishes the entry into every model call's frame.
  Omission preserves an existing entry's pin; a new non-profile entry defaults
  to unpinned, while `profile` remains pinned. An omitted id is content-addressed —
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

`recall` is exact and transparent. The first page returns a cursor that binds
the scope's complete snapshot, normalized filters, ordering, and position.
Every continuation reads that snapshot or returns an explicit
stale/invalid-cursor result. Concurrent changes therefore cannot create gaps,
duplicates, or moving-page semantics.

| scope | snapshot | order and continuation |
|---|---|---|
| current memory | semantic head | memory id; exclusive `afterId` |
| semantic history | semantic head | descending semantic sequence; exclusive `beforeSeq` |
| blob | immutable blob address | byte or part offset |
| provider artifact | semantic head plus artifact-ledger revision | reply sequence and artifact position |

Provider artifacts need an operational revision because they may change without
a semantic append. A semantic snapshot alone is insufficient.

Queries provide:

- current memory set by default,
- `scope:history` for transcript history, including memory-edit calls,
- filters by id, keyword query, time range, limit, and, for `scope:history`, kind
  or source,
- current-memory records ordered by id, with exclusive `afterId` and
  `nextAfterId` positions inside the fixed snapshot,
- history records ordered by descending semantic sequence, with their sequence
  included in every result,
- an exclusive `beforeSeq` position and `nextBeforeSeq` continuation; filters
  apply before the limit, so repeating the same query within the returned
  snapshot reaches every matching record,
- blob-bearing records retain semantic sequence and part indexes plus their
  content-addressed image/blob handle; `scope:blob` returns that image or bounded
  text content with `nextOffset` continuation rather than replacing it with a
  summary,
- readable provider artifacts are recalled separately by reply sequence and
  artifact position with their complete view-lineage binding and provenance;
  they are operational artifacts, not semantic reply content,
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

The runtime trims only projected closed semantic groups, never semantic history.
A trimmed view records the exact omitted semantic prefix in semantic sequence
coordinates. Every input, model response, and tool result is tested as
an actual Core-frame candidate before commit. Content that does not fit is
durably published behind typed content-addressed blobs; the loop then admits the
largest preview that satisfies the same frame predicate.
Structured content uses one typed composite blob and one handle, so the minimal
view is bounded independently of the number of original parts. Mixed model
responses retain calls between bounded text-run markers backed by one exact
ordered-response blob. There is no fixed per-message threshold.

## Furnishing

The App folds every pinned entry into opaque `StandingMaterial`, so a new or
resumed model call receives its standing facts without depending on a first
recall. Core measures and orders that value but does not choose, parse, or edit
memory. The model decides what is pinned; the standing material is never trimmed
or ranked.

Core `FrameFit` is exact under its documented character charge. Its progress
reserve is derived from the canonical elision marker and bounded minimal
content/result representations, then proven to admit the independently
meaningful input and reply progress frontiers under the same measure. The App
checks it when admitting genesis, publishing a
catalog, and editing resulting pinned material. A change that would make the
standing frame unschedulable is refused without changing memory.
Provider-native token/request fit is a separate App gate; provider rejection
leaves the model step due and preserves all content.
Only the recent tail shrinks to fit the budget. A multi-tool reply reserves room
for a minimal result for every accepted call; each real result is admitted while
preserving that closed-group invariant. If even a handle-only candidate cannot
fit, the operation stops without committing fabricated semantic history. The
working context is not separately furnished; recent messages carry it.

For a returned memory edit with a valid receipt, the terminal result is also
admitted against the prospective pinned frame and the complete current candidate
group. The live map advances only after that exact `ToolResolved` commits; a
fixed standing-frame reserve is not used as a substitute for this check.

Blob addresses cover media type and bytes together; image handles also carry the
derived byte length. Memory admission and provider rendering resolve the entire
tuple through the verified store before use. Missing, corrupt, relabeled, or
resized handles fail rather than changing what a recorded frame digest means.

The current joined `spawn` child has separate genesis, semantic history, and
memory; parent memory is not implicitly shared. Its scratch store is deleted
after successful rest and join. Stable call-linked child identity and recovery
remain deferred, so an open parent attempt with no conclusive child evidence
blocks rather than creating another child by replay.
