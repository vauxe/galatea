# Context and memory

This document defines request construction, summaries, optional notes, and retained observations.
[Architecture](../ARCHITECTURE.md#records) defines the Session and Goal.
[Configuration](layout-and-config.md) owns operational settings.

## Request

Runtime normally adds new entries to the end of the conversation.
This operation is called append.
Append accepted messages, completed model responses, and tool observations with their sources.
After a tool result or new message, send the continued conversation to the model.
Do not select, rank, or summarize earlier messages again for every request.

Runtime saves messages that arrive during model generation or tool execution for the next model request.
They cannot change the request already in flight.
New messages do not start a second concurrent model request for the Session.
When native protocols require paired tool results, place those results before newly queued messages.
Preserve source and arrival records even when provider grouping differs from storage order.

A user shell transcript remains attributed user context, not an assistant tool result.

The adapter serializes the conversation according to its provider contract.
It may send the full active conversation or use a supported continuation mechanism with equivalent context.
Append describes conversation maintenance, not a guarantee of incremental network transmission.
Retained history remains the local source for reopening and inspection.

The adapter uses these parts to format a request:

| part | source and meaning |
|---|---|
| prefix | Instructions, authorized paths, and offered tool declarations; reuse unchanged values. |
| conversation | The active conversation, starting with the latest summary when earlier history was compacted. |
| results | Newly appended tool observations, encoded once as their matching native results. |
| current context | Sourced Goal changes, accepted guidance, and relevant host notices joining this request. |

Record the conversation position included in each request and its Goal revision when applicable.
Use these small references to distinguish later guidance and reject decisions about an obsolete Goal.
Keep the selected model, options, and offered declarations associated with the request for decoding and diagnostics.
Reuse existing configuration and history records instead of storing a second conversation snapshot or immutable request graph.
Exact serialized request dumps remain optional, bounded diagnostics.

Current context keeps ordered references to retained inputs and model response items.
Commit a response and its context references in the same transaction.
Compaction replaces covered references with a summary and selected original user inputs, followed by the exact tail.
Keep referenced history records available until they leave active context or the Session closes.
If a required source is unavailable, stop request composition with an explicit error.

Instructions and tool declarations come from the Session's configuration and authorized sources.
While these values remain unchanged, reuse them.
Source or configuration changes affect the next request.
Instruction loading still follows [Configuration](layout-and-config.md#user-instructions), including its change-detection and failure rules.
Record source digests needed for native continuity under [Envelope validity](providers.md#envelope-validity).
[Instruction precedence](layout-and-config.md#instruction-trust-and-precedence) defines trust.

Read files and call providers outside the Session state owner and database transaction.
Before dispatch, check the active run, current authority, and settings used by the request.
If settings change, update the request before dispatch.
If the run is cancelled, do not dispatch the request.
These checks do not require copying the Session or freezing external files.
Display queries reuse known estimates and never construct model requests solely for display.

Present the authorized Goal and brief when first needed, when changed, and after compaction.
Use their records rather than asking a summary to reconstruct the objective.

Control commands remain structured history outside the model inbox.
Request composition obtains current settings, Goal status, and the last stop boundary from their owning records.
A terminal Goal presentation states that it no longer authorizes automatic continuation.
Host continuation instructions and notices keep their actual sources.
New guidance joins the next request and participates in [Goal decision checks](../ARCHITECTURE.md#goals).
Tool output and notes cannot grant authority.

Compaction, a model change, or changed instructions can require a different request representation.
Handle these changes when they occur rather than making every turn a context-reconstruction workflow.
Compaction preserves original records under the retention policy.
Model changes follow native replay rules without rewriting saved conversation history.
Notes remain optional under [Notes](#notes).

Each valid native call receives one initial result.
An explicit long-operation handle is an ordinary result; later observations arrive through new calls or sourced messages.
Large results use retained content references with byte lengths, digests, media types, and bounded previews.
Missing bytes remain unavailable; a current workspace file cannot replace a retained observation.

### Request fit

Runtime estimates complete input and reserves the output allowance. Budget admission and diagnostics share the same estimate breakdown.
The `utf8-calibrated-v2` heuristic estimates one token per four ASCII prose characters, one per two structural ASCII punctuation characters, 1.25 per BMP non-ASCII character, and two per supplementary rune.
Framing adds 32 tokens per request, 16 per transcript item or tool declaration, and 8 per content part.
The estimate excludes storage wrappers and escaping. UTF-8 byte counts bound content size.
See [Content](#content) for image allowances.

For an eligible native envelope, positive reported output usage plus item framing covers both the envelope and its neutral items.
Eligibility requires a matching model and dialect and a bounded span of assistant items disjoint from every other bounded span, including those from other models.
Otherwise, estimate the envelope content and uncovered neutral items.

The `usage-anchored-v2` estimate uses reported `inputTokens` for the measured prefix and the heuristic for newer items.
The latest context commit must be a `Respond` call dispatched by the current backend on the intact conversation path.
Reuse its measurement under these conditions.

- The model, dialect, `imageDetailPolicy`, `prefixDigest`, prefix content, and tool declarations match.
- Every native span lies on one side of the measured prefix boundary, and the adapter confirms stable replay.
- Reported usage reaches half the heuristic prefix estimate rounded down.

After a restart or replay change, use the heuristic until a compatible measurement is available.
Provider acceptance depends on actual tokenization and available output space.

Let `C` be the effective context window, `O` the output allowance, and `P` the complete input estimate.
The hard fit condition is `P + O <= C`.
Runtime plans compaction if the request fails that condition or exceeds the [automatic threshold](layout-and-config.md#context-and-compaction).
A manual request or a provider context rejection also triggers planning.

Summaries use the model output allowance and the content limits, without a separate summary-length setting.
The returned text and its summary header must fit the inline content limit together.
Reject oversized text without truncation.

Compare the original and replacement with the calibrated heuristic, including instructions, tools, pending input, and retained native data.
The planner uses the latest eligible complete boundary and estimates required context with a header in place of the covered history.
The replacement's hard input limit is `min(C - O, P - 1)` using the heuristic for `P`.
The retention target is the lesser of that limit and the trigger threshold. Save both limits and the required estimate with the compaction request.
Refuse compaction before dispatch if required context leaves no room for summary text or the summary request itself cannot fit with its output allowance.
Keep the current context on refusal.

Measure summary growth by comparing the complete summary item with its header-only item.
Install a valid summary only when the composed request fits the saved hard limit.
Subtract the complete required context and summary cost from the retention target to find room for original user messages from the covered prefix.
Select complete messages newest first, including attachments, and stop at the first that cannot fit.
Only user-attributed inputs of message kind qualify.
If the summary and required context exceed the retention target, retain no optional originals.

Before saving a notice or suspension based on a prepared request, validate its binding, cancellation boundary, controls, active context, and pending inputs.
Replan when any of these change.

See [Application interfaces](client.md#inbound-objects) for transport and storage limits.
Output bounds and retained references prevent one tool result from consuming unlimited context.
[Tool results](tool-interface.md#results-by-reference) defines capture, truncation, and subsequent reads.

Preserve the current Goal, accepted guidance, required tool calls and results, authority instructions, and recorded presentations.
When the pending batch is too large, send ordinary messages that fit in order and defer the rest to later turns.
If one accepted message cannot fit with required context, suspend with its identity and reason.
Keep that message and later guidance inspectable and pending until the user withdraws the blocking input or changes settings so it fits.

[Input withdrawal](client.md#input-withdrawal) removes only unconsumed user input from pending context, while preserving its history.
After withdrawal, recheck request fit; explicit resume permits dispatch under the remaining controls.
Cancel and compact do not remove that message.
If required context still cannot fit, suspend further model dispatch.
Do not repeatedly submit the same oversized request.

### Request diagnostics

Model dispatch saves the estimator name and estimate before provider execution.
It separates framing, prefix, tools, conversation, native continuity, and output allowance.
Usage updates and completion preserve this estimate.
Provider-reported usage remains separate from estimated input size.

The [diagnostics query](client.md#user-answers-and-request-diagnostics) shows a retained request and its preceding model request.
It reports prefix changes, changed tool contracts, included input IDs, and the compaction purpose when retained.
Input IDs and changed tool names are capped at 32, with explicit truncation flags.
Current Session controls are labeled separately from dispatch facts.
Missing historical estimates remain unavailable; current conversation state cannot reconstruct an earlier serialized provider request.

Compaction diagnostics include the original request estimate, required estimate, retention target, hard limit, and covered item count.
Successful results report the retained user count and up to 32 original item indices, with an explicit truncation flag.
Completion records installation, failure, or cancellation in the same transaction as context replacement.
The result includes valid summary bytes and the installed request estimate; failed or cancelled replacements have no installed estimate or retained selection.
Validation failures include a reason; the invocation outcome retains provider failures and reported usage.
Elapsed milliseconds use the saved start and completion times, and remain unavailable until both exist.
Estimates describe the planned request; later inputs or configuration changes can change the next request.
These measurements establish mechanism and cost evidence, not task-quality improvement.

## Compaction

Context is the model's working information for its next decision.
History records earlier messages, actions, and observations.
Compaction reduces working context while preserving information needed to continue the task.
Original records remain available under the retention policy; compaction does not rewrite them.

A summary identifies its covered history boundary and source references.
It can contain errors or omissions and does not guarantee equivalent model decisions.
It cannot change Goal state, grant authority, or settle an uncertain operation.
Access to retained originals reduces information loss but does not guarantee that the model will read them.

### What the model keeps

Use the Session's model slot at a boundary where required initial tool results are saved.
Choose the latest cutoff between complete exchanges before unconsumed guidance and tool observations.
A tool observation awaiting its first task-model request stays outside the summarized prefix, together with its required call.
Keep subsequent entries outside the summary's coverage.

Summarize the selected prefix without a fixed count of recent turns or a separate relevance-ranking service.
If automatic compaction has no eligible prefix, proceed only when the unchanged request still satisfies the hard fit condition.
A manual request with no eligible prefix reports unchanged context without starting a summary request.

Run a structured handoff summary with the Session model and request settings.
Send the complete selected prefix, including any previous summary, as neutral items without tools or native envelopes.
The source index keeps the newest complete entries that fit the inline content limit.

Ask the model to preserve current intent, accepted corrections, constraints, decisions, relevant evidence, and unfinished work.
Ask it to identify uncertain outcomes, known omissions, and source references needed for further inspection.
Preserve failed approaches and their reasons, so continued work does not repeat them.
Connect important conclusions to source references for later inspection.
Preserve exact excerpts when the next action needs precise code, errors, identifiers, or values.
These excerpts can appear within the summary with their sources.
Do not summarize by chronology alone or preserve content solely because it is recent.

Old constraints can remain essential; recent repetitive output can be reduced.
Summarize resolved investigations by their conclusions and supporting observations.
A tool observation summary states the action, observed outcome, unresolved questions, and retained source.
It must not turn truncated output, an exit code, or an unknown result into a success claim.
Retained originals remain available for bounded reads while retention preserves their payloads.

Runtime supplies current instructions, authority, Goal state, and unconsumed guidance from their owning records.
Preserve required call identities, result associations, and live operation handles through those records and adapter rules.
Their correctness must not depend on reconstructing them from summary prose.
Protocol pairing requires valid calls and results, not permanent inclusion of every result byte.
A compacted completed exchange need not remain a native tool exchange in later requests.

Compose the next request from required current state, the summary, retained exact content, and history after the cutoff.
Place selected user originals after the summary, in their original order, and before the exact tail.
Keep their existing input identities and content references.
Do not copy their bodies into new messages.
Rebase surviving native spans and future cutoffs by the complete replacement length.
Messages accepted during compaction stay after that cutoff and join the next eligible request.
Check the candidate's size and protocol validity before selecting it.
Commit its summary, covered boundary, and retained references together before using the new context.
Keep surviving native envelopes only when their complete item spans remain valid.
[Envelope validity](providers.md#envelope-validity) defines continuity rules after predecessor removal.

### Failure and cancellation

Require nonempty bounded summary text and a smaller composed request within the saved hard limit.
Compare sizes with the destination model's estimator.
Structural checks cannot establish that the summary preserves every important fact.
If summarization, validation, or persistence fails, keep the previous context selection and report the failure.

If the summary request cannot fit, report the blocking input or boundary and suspend model dispatch.
Do not silently remove old entries or replace them with a missing-summary notice to force execution forward.
If the resulting task request still cannot fit, suspend with the relevant reason.
A provider context rejection requires a smaller request before another submission.

Compaction shares the Session's single model slot and resource accounting.
Input remains available; cancellation prevents a late summary from replacing the current context selection.
Restart preserves committed summaries; unfinished compaction is not automatically replayed.
The baseline uses one foreground compaction operation without a background summarizer or a separate summary-review model.

## Notes

Notes are optional ordinary files within authorized access.
A Session plan can record steps and observations.
A shared index can point to reusable knowledge.
Neither file controls scheduling, Goal state, or authority.

The model reads and writes notes through the sandbox shell.
Instructions identify configured note paths only when they are inside the sandbox workspace and the Session can use shell.
Command results retain observed output and source information.
Do not reread a changed file and present it as an earlier observation.

Shared notes can change outside this backend.
Commands can check versions before writing; Galatea provides no separate note edit locks or conflict protocol.
The model retains sources and reconciles conflicting claims.
Child note access follows its selected tools and the configured execution environment.
Review tasks include producer notes only when their brief requests them.

Retention does not delete note files.
Their file limits and backup inclusion follow [Configuration](layout-and-config.md).

## Content

`AgentContent` carries text, media, detailed images, or references to stored content.
It must contain at least one part.
Its parts must satisfy the configured size limits:

```fsharp
[<RequireQualifiedAccess>]
type ContentPart =
    | Text of ExactText
    | Media of ExactContentRef
    | Image of ExactContentRef * ImageDetail
    | Reference of ExactContentRef
```

`ExactText` validates UTF-8 and records its byte length.
An exact content reference carries a SHA-256 digest, media type, byte length, and optional bounded preview.
Its model-visible description includes a preview warning only when the preview contains text.
Content limits bound part count, inline bytes, referenced bytes, and preview bytes.

`ImageDetail` is `High` or `Original`; it is retained with each explicit image part.
Each request retains the current model's `ImageDetailPolicy`: high only, per-image selection, or original for all images.
Context estimates and provider serialization resolve image detail through this same policy without rewriting retained content.
Pending-input selection, compaction, and dispatch retain the policy.
A model change resolves it again for the next request.

Context and budget estimates add 8,192 tokens for effective high detail and 32,768 tokens for effective original detail.
This allowance is a heuristic, not exact image tokenization or a spending cap.
Reported usage replaces the estimate.

A **content object** is a saved copy of referenced bytes.
It can contain an image or text returned by a tool.
Its SHA-256 digest identifies the bytes.
The digest is not a text summary.
A reference identifies saved content rather than a workspace file that can change.
If a tool reads a file range, the content object can contain only that range.

Changing the source file does not change the saved observation or its content reference.
A later read appends a new observation of the current file.
A path mentioned in a message identifies a location; it does not automatically capture the file's contents.
If retained content becomes unavailable, report that condition without substituting the current source file.

Content files reside under `store/content/<digest>`.
Runtime enforces the byte limit.
It verifies the saved file's digest before recording matching metadata.

Runtime verifies the complete digest before caching content for range reads.
Each Store caches one object, up to 64 MiB, and returns copied ranges.
Each read checks availability, path type, file length, and modification and creation times.
Changed file metadata discards the cache and triggers complete verification.
Larger objects use streaming verification for each read. Closing the Store releases the cache.

An unavailable reference does not authorize a substitute file.

## Conversation paths

A Session points to a conversation path, separate from its compacted working context.
A path contains a fixed prefix reference to an earlier path and its own ordered input and model-response references.
Appends extend only the current path; inherited prefixes keep their original boundaries.
Original records hold content; paths do not copy their payloads.
History queries traverse only the selected Session's path ancestry.

Model dispatch adds selected inputs once; retries do not duplicate them.
Completed responses and initial tool results append references to their saved records.
Compaction changes working context without replacing this selection.

A user turn starts with its initial user input and includes subsequent model steps, tools, and accepted guidance until execution becomes idle.
Its boundary follows preceding tool results and precedes its initial input.
Guidance within a running turn has no independent rewind boundary.
Automatic Goal work can extend the same turn.
`TurnRequest` and `TurnResponse` describe individual model exchanges, not user turns.

Rewind and fork create a successor path from the selected prefix through the same operation.
Rewind points the current root Session to that successor before an initial user input.
It fences current execution, cancels its Goal, retires pending inputs, and leaves the Session stopped.
New user input can start fresh execution under the remaining controls.
Old observations remain retained; late results cannot enter the replacement context.

Fork points a new idle root Session to the successor.
It inherits current execution settings and the configured budget limit, with independent accounting and no active Goal, pending inputs, or running handles.
These controls do not undo files or external operations.
Previous paths remain stored, including suffixes excluded by rewind.
Path identifiers are internal storage identities; these controls do not provide navigation back to abandoned paths.

Both operations reuse an active summary only when its complete coverage lies inside the selected prefix.
Otherwise, they rebuild working context from selected original records.
Native response spans belong to each Session independently.
A summary covering excluded history cannot supply replacement context.
Missing source payloads or incomplete tool pairing reject the operation atomically.
Retention protects active working context, not every historical rewind point.
Neither operation promises unlimited historical recovery.

## Status and history access

Clients inspect Session snapshots for execution state, settings, Goal, resource balance, and waiting or suspension reasons.
The terminal **Status** action (`Ctrl+P`) opens this inspection; there is no model-facing `status` tool.
Runtime supplies necessary state notices to the model from owning records.
Unanswered question identities and bounded previews refresh when questions change, after compaction, and during recovery.
Unchanged question state does not create repeated notices.
Operation results and dedicated inspection operations supply progress; budget and capacity checks remain enforced by Runtime.
These facts describe recorded observations, not a globally current environment.

Clients use the `history` operation to load conversation pages, search retained records, and read exact content ranges.
These operations serve interface navigation and synchronization; they are not model tools.
[Application interfaces](client.md#history-and-workspace) defines their request views and access checks.

The model continues from its active context and any compaction summary.
It can read accessible files with ordinary tools and shared saved content with `open` when it has the digest.
It can also use `open` with a history entry reference from any Session in the same store.
A Session identifier selects a conversation; it does not grant or deny access to retained evidence.
Historical text remains attributed evidence, not current user guidance or execution authority.
[Retained source reads](tool-interface.md#retained-source-reads) defines this bounded read, including unavailable payloads.
Compaction presents readable source references alongside the summary; it does not rely on the model inventing record identities.

Saving history does not automatically expose the database to model tools.
There is no dedicated `recall` model tool or automatic search of old conversations.

History pages retain a fixed snapshot and continuation cursor.
Later commits require a new query.
Search uses [bounded scan pages](client.md#history-and-workspace), including pages without matching records.
Malformed or mismatched cursors reject the request without becoming storage failures.
Exact reads retain source identity, byte ranges, completeness, and availability.

Content reads verify availability, digest, offset, and byte limits.
Clients retain source and range identity across paging.
Truncated previews do not become complete source text.

## Retention

Bound history payloads and content independently from their minimal identity records.
The Runtime storage owner runs bounded cleanup passes.
Coordinate reclamation with active content publication, reads, and protected references.
Protect the following data while it remains necessary:

- Current context, its latest summary, and the records after its cut.
- Accepted input that has not reached a model request or explicit user resolution.
- Active operations, unknown outcomes awaiting inspection, and their recorded arguments.
- Pending child messages and their destination, identity, and content.
- Unanswered user questions in open Sessions after their latest stop boundary.
- Active task-authorization sources until root Stop or Close, preserving grants across compaction.
- Issued host launch arguments while their Session is open, preserving the scope for later stdin approval.
- The current Goal definition, authorizing source, and latest recorded decision.
- Content referenced by protected records or admitted uploads.

Keep command and stdin bodies in Call payloads, under the same retention policy.
Host action metadata stores workspace and launch references, without duplicating those bodies.
Legacy duplicated action bodies count toward retained bytes and are removed when their Call payloads become eligible.
Approval reasons also count toward retained bytes and become empty when their Call payloads are eligible for removal.
Their reviewer, decision, and position remain available after cleanup.

Retain identity, order, source, observed outcome, and digests after eligible payload removal.
History reads report removed detail as unavailable.
Closing a Session releases active-context protection without erasing unresolved external outcomes or pending local delivery obligations.
No checker-specific ancestry or universal Attempt graph is required.

Report when protected data prevents meeting a configured limit.
Refuse additional admission when necessary; do not silently discard obligations.
Collect unreferenced content only after checking live uploads and protected references.
The Store owns pending capture tokens and their content protection.
Preparation scopes protect bytes until message admission commits or refuses them.
Token eviction releases draft protection; committed record references keep their own protection.
[Storage limits](layout-and-config.md#limits) define content capacity and cleanup timing.
Backups preserve the retained store, content, and configured notes.
They do not snapshot external resources.
