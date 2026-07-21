# Memory Design

This note describes current App-owned memory and recall behavior.
[README.md](../README.md#current-status) lists deferred work. Exact history
reachability is a substrate invariant; curation and pinning are App policy.

## Principle

The model is stateless and its context window is finite. Therefore:

- omitted frame content must remain reachable from authoritative history;
- semantic history is the lossless semantic record;
- the current memory set must rebuild from genesis plus journaled edits;
- reads return real content or honest emptiness;
- Runtime does not summarize or rank importance for the model.

## Shape

| layer | purpose |
|---|---|
| genesis baseline | Authoritative SQLite copy of the constitution and optional initial profile, including source provenance. |
| semantic history | Append-only `Input`, `Reply`, and `ToolResolved` events: the agent's experience. |
| operational records | Attempts, authority and catalog revisions, provider artifacts, delivery, and runtime failures. These are not agent experience. |
| current memory set | App-owned map folded from the optional genesis profile and successful journaled edits. Pinned entries become standing material. |
| projected messages | Append-order model view derived from closed semantic groups. |
| recent window | Bounded tail assembled for the next model call. |
| search index | Deferred derived index; never a source of truth. |

SQLite genesis and semantic history determine the current memory set. Files
under `memory/` are repairable, human-readable projections. Deleting, corrupting,
or editing them cannot change the live frame or recall results.

A correction must use a journaled memory tool call, so the previous value stays
reachable in history. The call records the complete edit intent. The current set
changes only when a `Returned` `ToolResolved` closes that exact call. App parses
the recorded arguments with the same function used during execution and applies
the edit at the terminal semantic record's commit time. This avoids a second
result type with separate lineage. After commit, App updates the live map and
files; restart rebuilds both from the same fold.

## Tools

| tool | behavior |
|---|---|
| `remember` | Creates or updates one entry. Optional `id` selects the entry; optional `pin` controls whether it appears in every frame. |
| `retire` | Removes an entry and its pin from the current set. History remains intact. |
| `recall` | Reads current memory, semantic history, blobs, or provider artifacts through exact filters. |

`remember` follows these rules:

- Omitting `pin` preserves the pin of an existing entry. A new non-profile entry
  defaults to unpinned. `profile` remains pinned.
- Omitting `id` uses the lowercase SHA-256 address of the complete structured
  content. Repeating identical content and pin state is a no-op; an explicit pin
  change still applies.
- A SHA-256-shaped ID cannot be rebound to different content.
- Other explicit IDs are mutable opaque keys, not path fragments. They contain
  only letters, digits, `_`, and `-`, with a bounded length.
- Reserved ID `profile` is the pinned standing self-entry whenever it exists.
  `pin:false` can unpin only non-profile entries.
- If the resulting entry is pinned, App checks `FrameFit` before commit and
  refuses an edit that would make the frame unschedulable.

Galatea exposes no project-owned raw filesystem tool. Memory tools journal every
accepted curation change. An owner-mounted MCP adapter is separate external
reach.

## Recall

`recall` is exact and transparent. Continuations are exclusive positions in the
current data, not fixed-snapshot cursors:

| scope | order | continuation |
|---|---|---|
| current memory | memory ID | `afterId` |
| semantic history | descending semantic sequence | `beforeSeq` |
| blob text | Unicode-scalar offset | `offset` / `nextOffset` |
| blob image | whole immutable image | no paging fields |
| provider artifact | descending reply sequence | exact `replySeq` or `beforeSeq` |

Concurrent changes may move later pages. Fixed-snapshot cursors remain deferred.
History and provider-artifact recall scan fixed-size store pages and retain only
enough matches for one result page and its continuation. Filters never require
loading the complete ledger.

Available filters are scope-specific:

| scope | filters |
|---|---|
| current memory | `id`, `query`, `since`, `until`, `limit`, `afterId` |
| history | `query`, `since`, `until`, `limit`, `beforeSeq`, `kind`, `source` |
| provider artifact | `query`, `limit`, `beforeSeq`, `replySeq` |
| blob | `hash`, `length`, `offset` |

Current memory is the default scope. Malformed, unknown, contradictory,
out-of-range, or scope-inapplicable fields are refused; they are never ignored
or broadened.

Results follow these rules:

- Current-memory rows are ordered by ID and return exclusive `afterId` and
  `nextAfterId` positions.
- History rows are ordered by descending semantic sequence and include that
  sequence. Filters apply before `limit`; pagination returns exclusive
  `beforeSeq` and `nextBeforeSeq` positions.
- Blob-bearing rows retain semantic sequence, part index, and the exact
  content-addressed handle. `scope:blob` returns a supported image whole when no
  paging fields are present. Text is bounded and returns `nextOffset`, never a
  summary. An offset beyond the end is refused.
- Provider artifacts are recalled separately by exact reply sequence or
  exclusive cursor. Results include complete model-view lineage and provenance.
  They are operational artifacts, not semantic reply content.
- No match returns an honest empty result.

Under `scope:history`, each semantic event becomes one or more attributed
records. Empty input, reply, and returned result still produce an explicit
record. `kind` and `source` filters match these values:

| kind | semantic event | source |
|---|---|---|
| `heard` | Idempotently accepted input. | Authenticated ingress principal. |
| `said` | Model reply text. | `I` |
| `called` | Model-authored tool call; text is its arguments. | Tool name. |
| `noted` | Tool result. | Tool name. |

Attempts, process lifecycle, authority, and delivery are operational evidence.
They belong in status or owner diagnostics, not history recall.

Semantic `search` is deferred. Do not add an embedding port without a concrete
tool, backend, and authority contract.

## Overflow

Invariant I4 in [ARCHITECTURE.md](../ARCHITECTURE.md#invariants) owns
closed-group elision and lossless blob projection. Locally:

- Runtime keeps only the newest complete-group suffix that can contribute to a
  frame. It never trims durable semantic history.
- A trimmed view records the exact omitted prefix in semantic-sequence
  coordinates.
- Recovery validates history and model-attempt lineage in bounded pages.
  Projection rebuilds stream over the store.
- There is no fixed semantic-content threshold. Every input, model response,
  and tool result is tested as an actual Core frame candidate before commit.

## Furnishing

App folds every pinned entry into opaque `StandingMaterial`. New and resumed
model calls therefore receive standing facts without first calling `recall`.
Core measures and orders this value but does not choose, parse, or edit memory.
The owner-seeded profile remains pinned; the model controls other pins. Standing
material is never trimmed or ranked.

`FrameFit` uses Core's deterministic UTF-16 charge:

- A length-prefixed field of length `n` costs `digits(n) + 1 + n`, the length of
  `n:value`. The rule applies recursively to standing content, projected
  messages, catalogs, tool data, and artifacts.
- Frame charge is the sum of system, elision, recent, and catalog charges.
- An image costs its metadata plus `4096 + 4 × byteLength`.
- Accumulation stops at `Int32.MaxValue + 1`, a sentinel above every legal
  budget, so overflow cannot equal the largest budget.

This metric is provider-independent, not a token estimate.
`contextWindow × 3` only selects its heuristic envelope.

Provider continuation payloads store separate digest and UTF-16 length
metadata. Runtime scans payload-free metadata newest-first and loads only
compatible payloads whose aggregate raw length fits the frame envelope. The
first compatible payload outside the envelope remains as a length-only cutoff.
Core charges that cutoff while choosing the newest complete-group suffix, so a
bounded read cannot silently remove a required continuation.

The progress reserve charges the canonical minimal lossless content handle,
maximum semantic and elision coordinates, and maximum bounded `Principal`. It
then admits the larger of the independently meaningful input and reply
frontiers. App checks this reserve when admitting genesis, publishing a catalog,
or changing pinned material. An unschedulable change is refused without changing
memory.

Provider-native token and request fit remain deferred. Provider rejection leaves
the model step due and preserves all content.

Only the recent tail shrinks to fit. A multi-tool reply reserves room for a
minimal result for every accepted call. Each real result must preserve that
closed-group invariant. If even a handle-only candidate cannot fit, the
operation stops without fabricating semantic history. Recent messages already
carry the working context; it is not furnished separately.

For a returned memory edit, App derives the normalized edit from the recorded
call and tests it against both the prospective pinned frame and the complete
current candidate group. The live map changes only after that exact
`ToolResolved` commits. A fixed standing-frame reserve cannot replace this
check.

Blob address binding and read verification follow I4.

A `spawn` child has separate curated memory. Parent memory is not shared
implicitly. After successful rest and join, App deletes the scratch store. See
[Joined Scratch Spawn](layout-and-config.md#joined-scratch-spawn).
