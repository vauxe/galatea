# Context and memory

This document defines model requests, conversation summaries, notes, and history searches.
[Architecture](../ARCHITECTURE.md#records) defines the records.
[Layout and configuration](layout-and-config.md) defines configuration.

## Request

Each model request combines instructions, conversation history, and new input.
Adapters arrange four parts for the provider's protocol:

| part | content | changes |
|---|---|---|
| prefix | App supplies bundled instructions, working paths, optional user `AGENTS.md`, authorized workspace `AGENTS.md` files, and offered tool declarations. | A source change changes the prefix. |
| conversation | Runtime supplies the latest summary, retained assistant turns, tool items, presentations, and control notices. | Runtime appends items between compactions. |
| results | Runtime supplies one initial native result for each model-issued tool call from the last turn. | Each turn has its own results. |
| other Inputs | Runtime supplies the remaining ready Inputs consumed by this turn, in `position` order. | Each turn consumes its selected Inputs. |

Tool results precede other Inputs.
The adapter uses the native format of its [dialect](providers.md#dialects).
After a request commits, Runtime retains these items in the conversation.
Runtime does not edit recorded items.

Stored requests reference shared immutable context.
Prefixes and tool declarations are stored once per distinct value.
Conversation and native-envelope lists share unchanged prefixes through linked entries.
The store reads referenced entries and their ancestors in one query per request.
It verifies content digests before reconstructing the exact item order and native data.
Attempt encoding and decoding explicitly save and load context; JSON converters perform no database operations.
History search and byte offsets apply to the reconstructed record.
Retention removes shared entries after their final retained request is removed.

User-run shell records enter as sourced, context-only user messages.
They do not become assistant tool calls or native tool results.
Each record identifies the command, execution environment, directory, and observed outcome.
The record also carries bounded output and retained content references.
The output supplies data, not instructions or authority.
A claim of success in that output does not satisfy a required check.

These messages follow ordinary ordering, compaction, and retention rules.

Runtime constructs the prefix from its sources each turn.
It records the prefix digest with the request.
A source change takes effect on the next turn without forcing compaction.
[Agent instructions](layout-and-config.md#user-instructions) defines file locations, loading order, and failure behavior.
[Envelope validity](providers.md#envelope-validity) defines the effect on native replay.

[Instruction trust and precedence](layout-and-config.md#instruction-trust-and-precedence) defines how workspace instructions relate to user instructions and enforced authority.

File preparation runs separately from the scheduler.
Each Session has at most one preparation task.
Before using its result, Runtime validates the captured binding, presentation epoch, and cancellation boundary.
It then reads current conversation records and pending Inputs to construct the request.

Scheduling uses the token estimate calculated during request preparation.
While those three values remain valid, client snapshots reuse that estimate.
Display queries do not reread instruction or notes files.
They do not construct a request solely for display.

The prefix excludes the turn number, clock, queue depth, and omission counts.
`status` supplies detailed snapshots.
Changes that affect decisions arrive as sourced Inputs outside the prefix.
Examples include goal revisions, deadline exhaustion, and child blockers.
Cache reuse follows the provider's rules.

Runtime presents the current goal or delegation brief from records.
When both have the same work definition, Runtime presents that definition once and retains the brief's selected context.
The presentation includes requirements, deadline, and source references.
It appears on the first turn, after compaction, and after relevant changes.
Runtime retains this bounded presentation with the request.
A summary or note cannot replace the authorized objective or increase its authority.

Adapters render tool calls and results as native items.
They do not replace these items with labeled text.
Adapters resend reasoning items only when their replay rules permit it.
[Dialects](providers.md#dialects) defines those rules.

A deferred completion arrives after its Call already has an initial native result.
The completion therefore renders as a user item that names the Call.

If tool text exceeds `tools.inline_result_bytes`, Runtime presents content references with digests, media types, byte lengths, and previews.
`open` reads the remaining retained bytes.

Runtime estimates retained response replay from reported usage when applicable.
It uses conservative estimates for other content.
[Context and compaction](layout-and-config.md#context-and-compaction) defines those estimates.
If the request does not fit, Runtime first tries compaction.

Required context includes the prefix, retained history, tool declarations, and non-message Inputs.
Results and presentations are non-message Inputs.
If required context fits with reserved output, Runtime selects ordinary messages that also fit.
It leaves the other fitting messages queued for later turns.
If one message cannot fit with required context, Runtime retires it and records a control Input in its Session.
Clients receive that refusal with its retained Input identity and position.
The refusal remains visible in history but does not enter later model requests.
If required context cannot fit, Runtime pauses dispatch without dropping context or splitting a native tool round.
Context preparation failures and pauses publish their committed control Input to the owning Session.

Runtime identifies the records covered by each summary.
The compaction instruction asks the model to identify known omissions.
`recall` reaches every retained record in its authorized scope.

## Compaction

Compaction replaces older conversation content with a summary Input.
The original records remain available through `recall` under the retention policy.
The summary can contain errors.
Runtime attempts compaction when a request exceeds `compaction.threshold_tokens`.
It also attempts compaction after a provider rejects context size or after a `compact` control.

### What the model keeps

The cut falls between turns with complete initial tool results.
Every model-issued call before the cut must have its initial result.
Runtime tries to retain `compaction.keep_recent_turns` recent turns.
If necessary, it can select a cut that retains fewer turns.
The summary header records the number retained.
Runtime never splits a tool round.

If `compaction.model` is unset, compaction uses the Session's model.
Otherwise, it uses the selected compaction model.
The request contains the latest summary and a prefix of subsequent items, starting with the oldest.
Runtime limits that prefix to fit the compaction model's window.
The portable request has no native envelopes or tools.
Adapter-specific optimizations must preserve the same retention and fit rules.

The compaction instruction asks the model to retain the task, accepted changes, decisions, and their reasons.
It also asks the model to identify unresolved problems, failing checks, changed artifact paths, known digests, and known omissions.

Runtime separately presents recorded open Calls and pending Inputs.
It also reconstructs the exact goal presentation from records.
These presentations do not depend on the model summary.

The summary Input records the cut `position`.
The next request uses the latest summary and every retained item after the cut.
The checkpoint saves native envelopes with complete, nonempty neutral spans that survive the cut.
It adjusts their `startIndex` values for the summary at the start.
It omits spans that cross the cut or have no retained anchor.

The checkpoint records whether compaction removed predecessor items.
Adapters can then discard dependent reasoning while retaining safe message and call metadata.
[Envelope validity](providers.md#envelope-validity) defines this selection.
Successful summaries and fallbacks use the same checkpoint after restart.
Another `compact` can replace the latest summary without editing the ledger.

### Failure and cancellation

Compaction must produce a smaller estimated context.
The cut records the source model.
Even if another model produces the summary, both size estimates use the source model.

If no cut fits the compaction model, Runtime cannot dispatch compaction.
For an automatic trigger, Runtime can use the request-fit rules above.
For an explicit `compact` or provider-size rejection, Runtime pauses dispatch and reports the problem.

If the replacement cannot reduce context size, Runtime blocks the compaction Call.
Runtime notifies the origin of the problem.
A request rejected by the provider must shrink before retry.

A valid summary contains non-empty text within `compaction.max_summary_bytes`.
Runtime validates the response format and size, not the summary's factual completeness.
Failures and invalid summaries have bounded retries under `limits.max_attempts`.
A context-size rejection can end retries earlier.

After those retries end, Runtime writes a bounded fallback.
The fallback identifies the covered boundary and directs the model to `recall`.
It states that no model summary is available.
It invents no decisions or outcomes.
Runtime presents current work separately from records.

If the fallback does not reduce context size, Runtime blocks compaction.
Ordinary model work resumes only when its request fits.

Compaction and turns share one model slot per Session.
Cancellation produces neither a summary nor a fallback.
The [cancellation boundary](../ARCHITECTURE.md#session-state) applies to compaction.

## Notes

`tools.local.notes` selects the notes root.
The default root is `notes/`, outside `store/`.
Each Session has its own plan.
Root Sessions share the index and knowledge files.
File tools expose authorized notes paths alongside `tools.local.root`.

An ordinary Session can write its plan even when its workspace is read-only.
A review brief determines whether the reviewer needs a plan.
The following paths are relative to the notes root:

| file | role |
|---|---|
| `sessions/<session>/plan.md` | The plan records the current task, steps, completed work, failures, and next action. |
| `index.md` | Each line identifies one note that the agent wants to find again. |
| other files | These files contain notes that the agent reads through `open`. |

When the presentation epoch changes, Runtime presents authorized plan and index files as one bounded user item.
This occurs on the first turn and after compaction or binding, goal, or brief changes.
Backup restore also resets the presentation epoch.
Missing files contribute no content.
A file edit alone does not refresh the presentation.
Model edits already appear as tool calls in the conversation.

A refresh appends a sourced presentation without editing history.
By default, reviews omit producer notes.
A brief can include producer notes as attributed evidence.
[Checks](tool-interface.md#checks) defines review inputs.

Two root Sessions can edit a shared note concurrently.
The [file adapter](tool-interface.md#local-file-tools) serializes version checks with overlapping writes.
If a patch is stale, it fails and requires a new read.
These checks prevent lost patch updates, not conflicting conclusions.
Writers retain sources and reconcile conflicting claims.
Notes never grant authority.

The model owns note content.
App supplies notes paths in the request prefix.
Runtime presents notes files without interpreting their contents.
Plans and notes are optional.
They do not replace the durable goal or cause the scheduler to continue work.

The ledger retains each bounded presentation and its source file digests in the transcript.
Resume reuses the recorded presentation.
It does not insert later file changes into old history.
The files remain the model's working knowledge.
Runtime does not version the notes directory.

Retention does not remove notes files.
File operations enforce their own limits.
The notes directory has no separate aggregate quota.
The portable backup includes this directory.
Child note access follows its inherited scope and any narrower brief, like other file access.

## Content

`AgentContent` carries text, media, or references to stored content.
It must contain at least one part.
Its parts must satisfy the configured size limits:

```fsharp
[<RequireQualifiedAccess>]
type ContentPart =
    | Text of ExactText
    | Media of ExactContentRef
    | Reference of ExactContentRef
```

`ExactText` validates UTF-8 and records its byte length.
An exact content reference carries a SHA-256 digest, media type, byte length, and optional bounded preview.
Content limits bound part count, inline bytes, referenced bytes, and preview bytes.

Context and budget estimates add 8,192 tokens for each image occurrence.
This allowance is a heuristic, not exact image tokenization or a spending cap.
Reported usage replaces the estimate.

A **content object** is a saved copy of referenced bytes.
It can contain an image or text returned by a tool.
Its SHA-256 digest identifies the bytes.
The digest is not a text summary.
A reference identifies saved content rather than a workspace file that can change.
If a tool reads a file range, the content object can contain only that range.

Content files reside under `store/content/<digest>`.
Runtime enforces the byte limit.
It verifies the saved file's digest before recording matching metadata.

Runtime verifies the complete digest before caching content for range reads.
Each Store caches one object, up to 64 MiB, and returns copied ranges.
Each read checks availability, path type, file length, and modification and creation times.
Changed file metadata discards the cache and triggers complete verification.
Larger objects use streaming verification for each read. Closing the Store releases the cache.

An unavailable reference does not authorize a substitute file.

## Status and recall

`status` returns a bounded Session snapshot.
The snapshot includes state, binding, current goal, waiting reason, deadline, and budget balance.
It also includes pending and blocked Calls, capacity, and offered tools.
Important changes arrive as Inputs, without a need for polling.

`recall` searches two scopes:

| scope | content |
|---|---|
| `history` | This scope contains the Session's Inputs, Calls, completed Attempts, usage, latency, and pending completions. Parents also receive child progress and reports. |
| `content` | This scope contains retained content metadata and exact references granted to the Session. |

Filters select text, Input source, kind, identity, and inclusive recorded-time bounds.
Text queries match case-sensitive substrings of decoded JSON string values.
If the payload exists, queries search its string values.
If retention removed the payload, queries search the surviving metadata strings.

Queries do not match JSON field names or persistence escape sequences.
They cannot cross separate string values.
A string containing JSON, such as native tool arguments, remains its original text.
`recall` does not recursively decode that embedded JSON.
Exact record reads return the original saved bytes.
Each result reports `exact`, `reference`, or `unavailable`.

Each page advances past at most 128 scanned records.
An empty result page can therefore contain a continuation token.
Pagination tokens retain the filter and the highest `position` visible when the search starts.
Malformed cursors cause request rejection. They do not count as storage failures.
Later commits appear only in a new search.
Serialized recall pages must fit the client response byte limit.
When necessary, the adapter returns fewer records and a cursor after the last returned record.
This reduction preserves the original snapshot. A single oversized record produces an error.
Runtime returns a detached page with a snapshot-preserving trim operation.
App encodes and bounds that page after the read transaction completes.

## Retention

By default, Runtime retains Input and Call result payloads.
Setting `max_history_bytes` enables bounded cleanup passes.
Each pass counts retained payload bytes.
It removes the oldest eligible payloads until it meets the budget or reaches its scan and mutation bounds.
After removing an Attempt, it reclaims unowned shared context before deciding whether to remove another payload.

The pass protects the following records and dependencies:

- For unended Sessions, Runtime protects the latest summary and every record after its cut.
  Without a summary, it protects the complete history.
- Runtime protects unsettled Calls and their ancestry.
- Runtime protects settled Calls that still owe delivery until delivery or cancellation.
  This protection includes destinations, due times, result data, and referenced content.
- Runtime protects running Attempts, their Call ancestry, and requests needed for recovery.
- Runtime protects unfinished child Sessions and their ancestry.
- Runtime protects each open goal and the Input authorizing its current revision.
- Runtime protects that goal's latest committed model request and last recorded decision.
- Runtime protects the latest check observation for each requirement and adapter.
  This protection covers open goals and unfinished children.
- Unended Sessions retain pending Inputs.
  Runtime also protects pending Inputs' source Calls and Inputs consumed by or derived from protected Calls.

Ended Sessions release their context protection, including history that was never compacted.
The remaining dependency protections still apply.
After consumption, earlier goal revisions and steering messages follow ordinary retention rules unless protected work still needs them.

Identities, positions, sources, lifecycle, outcomes, and digests remain durable.
`recall` marks removed detail as `unavailable`.
The host runs retention after recording abandoned Attempts at startup.
It runs retention again after execution shutdown.
At these checkpoints, Runtime also removes unreferenced content objects, orphan digest files, and recognized staging files.

During operation, the scheduler continues bounded payload passes and reports a budget blocked by protected records.
Online passes preserve content files because clients can capture attachments before admitting a message.
See [history limits](layout-and-config.md#limits) for batch sizes and retry timing.
