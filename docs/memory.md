# Memory Design

This note specifies current App-owned memory and recall behavior. Deferred work
is listed in [README.md](../README.md#current-status). Only exact history
reachability is a substrate invariant; curation and pinning are application
policy.

## Principle

The model is stateless and the context window is finite. Therefore:

- anything omitted from a bounded frame must remain reachable from authoritative
  history,
- semantic history is the lossless semantic record,
- the current memory set must be rebuildable from the authoritative genesis
  baseline plus journaled edits,
- reads must return real content or honest emptiness,
- the runtime must not summarize or rank importance on the model's behalf.

## Shape

| layer | role |
|---|---|
| genesis baseline | authoritative SQLite copy of the constitution and optional initial profile, with source provenance |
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
The call records the complete edit intent. The current set advances only when a
`Returned` `ToolResolved` closes that exact recorded memory call. The App parses
the recorded arguments with the same function used for execution and applies
the resulting edit at the terminal semantic record's commit time. No second
result type duplicates the call lineage. The live map and files advance
after semantic commit and rebuild from the same fold on restart.

## Tools

- `remember`: append or update a memory entry. An optional `id` upserts in
  place; an optional `pin` furnishes the entry into every model call's frame.
  Omission preserves an existing entry's pin; a new non-profile entry defaults
  to unpinned, while `profile` remains pinned. An omitted id is the lowercase
  SHA-256 address of the complete structured content. Identical content and pin
  state make a redrive a no-op; an explicit pin change still applies. A
  SHA-256-shaped id cannot be rebound to different content. Other explicit ids
  are mutable opaque memory keys, not path fragments; accepted ids use only
  letters, digits, `_`, and `-`, with a bounded length. The reserved id
  `profile` is the pinned standing self-entry whenever it exists; `pin:false`
  can unpin only non-profile entries. Any memory edit whose resulting entry is
  pinned is refused before commit if it would violate `FrameFit`.
- `retire`: remove a current curated item (its pin goes with it).
- `recall`: read current memory items or raw history by exact filters.

The current build exposes no project-owned raw filesystem tool. Curation goes
through memory tools so every accepted change has semantic evidence; an
owner-mounted MCP adapter is separate external reach.

## Recall

`recall` is exact and transparent. Current continuations are exclusive positions,
not fixed-snapshot cursors:

| scope | order and continuation |
|---|---|
| current memory | memory id; exclusive `afterId` |
| semantic history | descending semantic sequence; exclusive `beforeSeq` |
| blob | immutable address plus Unicode-scalar offset and length for text; supported images require no paging fields and return whole |
| provider artifact | descending reply sequence; exact `replySeq` or exclusive `beforeSeq` |

Concurrent changes can move later pages. Fixed-snapshot cursors remain deferred.
History and provider-artifact recall scan the store in fixed-size pages and keep
only enough matching rows to produce the requested page plus its continuation;
filters never require materializing the complete ledger.

Queries provide:

- current memory set by default,
- `scope:history` for transcript history, including memory-edit calls,
- scope-specific filters: current memory accepts `id`, `query`, `since`,
  `until`, `limit`, and `afterId`; history accepts `query`, `since`, `until`,
  `limit`, `beforeSeq`, `kind`, and `source`; artifacts accept `query`, `limit`,
  `beforeSeq`, and `replySeq`; blobs accept `hash`, `length`, and `offset`,
- malformed, unknown, contradictory, out-of-range, or scope-inapplicable fields
  are refused instead of being ignored or broadening the read,
- current-memory records ordered by id, with exclusive `afterId` and
  `nextAfterId` positions,
- history records ordered by descending semantic sequence, with their sequence
  included in every result,
- an exclusive `beforeSeq` position and `nextBeforeSeq` continuation; filters
  apply before the limit,
- blob-bearing records retain semantic sequence and part indexes plus their
  content-addressed image/blob handle; `scope:blob` returns a whole image only
  when no paging fields are supplied, or bounded text content with `nextOffset`
  continuation rather than replacing it with a summary; an offset beyond the
  text end is refused,
- readable provider artifacts are recalled separately by exact reply sequence
  or an exclusive sequence cursor, with their complete view-lineage binding and provenance;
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

Semantic `search` is deferred; do not add a speculative embedding port without
a concrete tool, backend, and authority contract.

## Overflow

Closed-group elision and lossless blob projection are invariant I4 in
[ARCHITECTURE.md](../ARCHITECTURE.md#invariants). Locally that means: the
runtime retains only the newest complete-group suffix that can still contribute
to a frame and never trims durable semantic history; a trimmed view records the
exact omitted prefix in semantic-sequence coordinates. Recovery validates
history and model-attempt lineage in bounded pages, while projection rebuilds
use a streaming store fold. There is no fixed semantic-content threshold — every
input, model response, and tool result is tested as an actual Core-frame
candidate before commit.

## Furnishing

The App folds every pinned entry into opaque `StandingMaterial`, so a new or
resumed model call receives its standing facts without depending on a first
recall. Core measures and orders that value but does not choose, parse, or edit
memory. The owner-seeded profile remains pinned; the model controls other pins.
Standing material is never trimmed or ranked.

`FrameFit` uses Core's deterministic UTF-16-based charge. A length-prefixed
field of length `n` costs `digits(n) + 1 + n` (the length of `n:value`); the
same rule recursively charges standing content, projected messages, catalogs,
tool data, and artifacts. The frame total is the plain sum of its system,
elision, recent, and catalog charges. An image costs its metadata plus `4096 +
4 × byteLength`. Accumulation stops at `Int32.MaxValue + 1`, a sentinel
strictly above every legal budget, so overflow cannot compare equal to the
largest budget. This is a provider-independent fit metric, not a token
estimate; `contextWindow × 3` only selects its heuristic envelope.

Provider continuation payloads persist with separate digest and UTF-16 length
metadata. Runtime scans that payload-free metadata newest-first and materializes only
compatible payloads whose aggregate raw length fits the frame envelope. The
first compatible payload outside the envelope remains a length-only cutoff;
Core charges it while selecting the newest complete-group suffix, so bounded
reading cannot turn a required continuation into an artifact-free message.

The progress reserve charges the canonical minimal lossless content handle,
maximum semantic/elision coordinates, and maximum bounded `Principal`, then
admits the larger of the independently meaningful input and reply frontiers.
The App checks it when admitting genesis, publishing a catalog, and editing
resulting pinned material. A change that would make the standing frame
unschedulable is refused without changing memory. Provider-native token/request
fit is deferred; provider rejection leaves the model step due and preserves all
content.

Only the recent tail shrinks to fit the budget. A multi-tool reply reserves room
for a minimal result for every accepted call; each real result is admitted while
preserving that closed-group invariant. If even a handle-only candidate cannot
fit, the operation stops without committing fabricated semantic history. The
working context is not separately furnished; recent messages carry it.

For a returned memory edit, the normalized edit derived from the recorded call
is admitted against the prospective pinned frame and the complete current
candidate group. The live map advances only after that exact `ToolResolved`
commits; a fixed standing-frame reserve is not used as a substitute for this
check.

Blob address binding and read verification follow invariant I4.

A `spawn` child has its own curated memory; parent memory is not implicitly
shared, and the scratch store is deleted after successful rest and join. The
spawn contract is in
[Joined Scratch Spawn](layout-and-config.md#joined-scratch-spawn).
