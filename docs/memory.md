# Context and memory

This document explains what the model receives, how long conversations are
summarized, and how the agent keeps notes and searches history.
[Architecture](../ARCHITECTURE.md#records) defines the records;
[Layout and configuration](layout-and-config.md) defines configuration.

## Request

Each model request combines instructions, conversation history, and new input.
The default layout has four parts, which adapters arrange for the provider's protocol:

| part | content | changes |
|---|---|---|
| prefix | bundled instructions and working paths, optional user `AGENTS.md`, authorized workspace `AGENTS.md` files, offered tool declarations | when a source changes; never between turns on its own |
| conversation | every native item since the latest summary Input: the summary, goal and notes presentations, assistant turns, tool calls, tool results, and control notices | append only |
| results | initial results of the last turn's model-issued tool calls, as native result items, one per tool call | each turn |
| other Inputs | the remaining ready Inputs this turn consumes, in `position` order | each turn |

Tool results precede other Inputs. The adapter renders them in the native
shape of its [dialect](providers.md#dialects). Once sent, these items are
part of the conversation and are never edited.

Rules:

- User-run shell records enter as sourced, context-only user messages, not
  fabricated assistant tool calls or native tool results. Include the command,
  execution environment, directory, observed outcome, and bounded output with
  retained content references. Output is data, not instructions or authority,
  and does not satisfy a required check merely by claiming success. These
  messages follow the ordinary ordering, compaction, and retention rules.
- Runtime renders the prefix from its sources each turn and records its
  digest. See [Agent instructions](layout-and-config.md#user-instructions) for
  file locations, loading order, and failure behavior. Source changes take effect
  on the next turn without forcing compaction; envelope validity follows
  [Provider boundary](providers.md#envelope-validity).
- File preparation runs separately from the scheduler, with at most one
  preparation task per Session. Runtime validates the captured binding,
  presentation epoch, and cancellation boundary before using its result, then
  reads current conversation records and pending Inputs to compose the request.
  Client snapshots reuse the latest prepared request's token estimate and do
  not reread instruction or notes files.
- The prefix contains nothing that depends on the turn number, the clock,
  queue depth, or omission counts. Detailed snapshots come from `status`.
  Changes that affect the next decision, such as goal revisions, deadline
  exhaustion, or child blockers, arrive as sourced Inputs outside the prefix. Cache reuse follows
  the provider's rules.
- The current goal or delegation brief, requirements, deadline, and source
  references are presented from records on the first turn, after compaction, and when they
  change. That bounded presentation is retained with the request. A summary
  or note cannot replace the authorized objective or strengthen its authority.
- Tool calls and results are the provider's native call and result items,
  never labeled text. Reasoning items are resent where the dialect keeps them;
  see [Dialects](providers.md#dialects).
- A completion of an earlier pending result cannot be a native result item,
  because its Call already has one. It renders as a user item that names the
  Call.
- Content above `tools.inline_result_bytes` is a reference with digest, media
  type, byte length, and preview. `open` reads the rest.
- Runtime estimates the request's token count for the selected model, using its tokenizer
  when available and a conservative ratio otherwise. When the request does not
  fit, Runtime compacts. When the prefix, the latest summary, the goal and notes
  presentations, and one Input still do not fit, Runtime refuses that Input
  with a problem its source can act on. It never drops items silently.
- A summary states which records it covers and what it is known to omit;
  `recall` reaches every retained record.

## Compaction

Compaction replaces older conversation content with a summary Input. The
original records remain available through `recall`; the summary may be wrong.
Runtime compacts when the request exceeds `compaction.threshold_tokens`, the
provider rejects it as too large, or a `compact` control arrives.

### What the model keeps

The cut falls between turns, after every model-issued tool call in the earlier
turn has an initial result. Runtime retains the newest
`compaction.keep_recent_turns` turns. If they prevent fit, it reduces that
count and records the reduction with the summary. It never splits a tool round.

A compaction Call uses `compaction.model`, or the Session's model when unset.
Its request contains the latest summary and the oldest items after it that
fit the model's window. The portable request has no envelopes or tools;
adapter-specific optimizations follow the same retention and fit rules.
The summary preserves:

- the task and accepted changes;
- decisions and their reasons;
- unresolved problems and failing checks;
- changed artifacts, by path and digest, and known omissions.

Runtime adds open Calls and pending Inputs from its records and rebuilds the
exact goal presentation separately. Neither depends on the model summary.

The summary Input records the cut `position`. The next request uses the latest
summary and every item after the cut. Retained turns keep their text and tool
items; adapters drop envelope pieces tied to removed items under
[Envelope validity](providers.md#envelope-validity). Another `compact` can
replace the latest summary without editing the ledger.

### Failure and cancellation

Compaction must advance the cut or reduce the estimated request size. If no
content fits or the request cannot be made smaller, Runtime blocks the Call
and notifies the origin. A provider-rejected request must shrink before retry.

A valid summary is non-empty text within `compaction.max_summary_bytes`. Failure or an
invalid summary retries up to `limits.max_attempts`. Runtime then writes
a bounded fallback: references to covered records, open Calls, pending Inputs,
and a notice that the model summary is unavailable. It invents no decisions
or reasons. The Session continues only if the rebuilt request fits; otherwise
the compaction Call blocks.

Compaction and turns share one model slot per Session.
Cancellation produces neither a summary nor a fallback and follows the
[cancellation boundary](../ARCHITECTURE.md#session-state).

## Notes

`tools.local.notes` names the notes root, by default `notes/`, outside `store/`.
Each Session has its own plan; root Sessions share the index and knowledge
files. File tools expose authorized notes paths alongside `tools.local.root`.
An ordinary Session may write its plan even when its workspace is read-only;
a review brief determines whether the reviewer needs a plan. Paths below are
relative to the notes root.

| file | role |
|---|---|
| `sessions/<session>/plan.md` | the current task, its steps, which are done, what failed, and what is next |
| `index.md` | one line per note the agent wants to find again |
| other files | notes; read through `open` when the index points to them |

By default, Runtime presents the plan file and notes index as one bounded
user item on the first turn and after each summary, when either file exists.
Context policy can select a smaller relevant set or refresh it when needed.
Missing files require no creation and contribute no content.
The model's edits already appear as tool calls in the conversation; avoid
repeating unchanged content. A refresh appends a sourced presentation rather
than rewriting history. Reviews omit producer notes by default; a brief may
include them as attributed evidence. See [Checks](tool-interface.md#checks).

Two root Sessions may edit a shared note at the same time. The
[file adapter](tool-interface.md#local-file-tools) serializes version checks
with overlapping writes, so a stale patch fails and rereads. This prevents
lost updates between those patches, not conflicting conclusions. Writers
retain sources and reconcile conflicting claims; notes never grant authority.

Rules:

- The model owns the content. The bundled instructions teach the
  conventions. Runtime presents the files and does not interpret them.
  Plans and notes are created as needed, not required for every task. They do
  not replace the durable goal or cause the scheduler to continue work.
- The ledger retains each bounded presentation with its source file digests
  as part of the transcript. Resume reuses that presentation rather than
  rereading changed files into old history. The files themselves remain the
  model's working knowledge; Runtime does not version the notes directory.
- Retention never touches the directory. The file limits bound its size.
  The portable backup includes it.
- Child note access follows its inherited scope and any narrowing in the
  brief, like other file access.

## Content

`AgentContent` carries text, media, or references to stored content. It must
be non-empty and stay within the configured size limits:

```fsharp
[<RequireQualifiedAccess>]
type ContentPart =
    | Text of ExactText
    | Media of ExactContentRef
    | Reference of ExactContentRef
```

`ExactText` validates UTF-8 and records its byte length. An exact content
reference carries a SHA-256 digest, media type, byte length, and optional
bounded preview. Content limits bound part count, inline bytes, referenced
bytes, and preview bytes. Context and budget estimates add an 8,192-token
allowance per image occurrence. This is a heuristic, not exact image tokenization
or a spending cap; reported usage replaces the estimate.

A **content object** is a saved copy of referenced bytes, such as an image or
text returned by a tool. Its SHA-256 digest identifies the bytes; it is not a
text summary. A reference identifies the saved content rather than a workspace
file that might later change. Reading only a range of a file can produce an
object for that range; it need not contain the whole file.

Content files live under `store/content/<digest>`. Runtime checks the byte limit
before saving content. It writes and flushes a temporary file, verifies its
digest, then records matching `content_objects` metadata. Before returning the bytes, a read checks the
reference, metadata, file length, and digest.

## Status and recall

`status` returns a bounded snapshot of the Session:
its derived state, binding, current goal and waiting reason, deadline, budget
balance, pending and blocked Calls, capacity, and offered tools. Important
changes also arrive as Inputs; polling is not required to learn them.

`recall` searches two scopes:

| scope | content |
|---|---|
| `history` | Inputs, and Calls with their Attempts, usage, latency, and pending completions, of the Session and, for a parent, its children's progress and reports |
| `content` | retained content metadata and exact references |

Filters select text, principal, kind, identity, and inclusive recorded-time
bounds. Each result reports `exact`, `reference`, or `unavailable`.
Pagination tokens retain the filter and the highest `position` visible when
the search starts. Later commits appear only in a new search.

## Retention

Payloads of Inputs and Call results remain available by default. Setting
`max_history_bytes` enables bounded cleanup passes. A pass counts retained
payload bytes and removes the oldest eligible payloads until the budget is met
or its scan and mutation bounds are reached.

The pass protects:

- the latest summary Input of every Session and every record after it;
- every Call that is not settled, and its ancestry;
- settled Calls that still owe a delivery, including their destination, due
  time, result data, and referenced content, until delivery or cancellation;
- running Attempts and their Call ancestry;
- the turn request needed to recover a running Attempt;
- child Sessions that have not ended, and their ancestry;
- the current nonterminal goal, its authorized revisions and steering Inputs,
  required evidence, and recorded decision or continuation sources.

Identities, positions, principals, lifecycle, outcomes, and digests remain
durable. `recall` exposes removed detail as `unavailable`. After the database
pass, Runtime removes unreferenced content objects, their digest files, orphan
digest files, and recognized staging files. Runtime runs retention after
recovery and before a clean close.
