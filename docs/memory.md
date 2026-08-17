# State, Memory, and Context

Durable agent state carries continuity across process, provider, and tool
sessions. A thread is a persistent stream of related work within that state.
Each model call receives a bounded context projected from the state.

## Store

One runtime-owned directory persists agent state. It contains both semantic
records accepted by transitions and mechanical records needed to recover
unfinished work:

```text
store/
  state.sqlite
  dispatcher.lock  # physical dispatcher fence
  content/
  views/        # optional, generated
```

`state.sqlite` is the store's authoritative index and transaction boundary. It
stores the agent identity, the recorded seed and source, current profile,
goals, and memory, history, pending events, and threads, model calls and their
contexts, actions and recovery attempts, reminders, stable identities and
revisions, resource accounting, and references to retained content. It does
not store working-directory files, secrets, generated views, or disposable
caches and logs.

Replies use the ordinary action attempt and action change tables. Reply
delivery changes are silent acknowledgments. Tool-operation changes retain
event and history references for the next decision.

SQLite lets one transition update related records atomically and concurrent
runs detect conflicts. Recovery evidence remains distinct from accepted
observations when runs share a store.

`dispatcher.lock` physically excludes a second dispatcher until the current
one can no longer send. Its owner and generation are recorded in
`state.sqlite`; the lock file itself is not durable evidence and may remain
after fencing.

Exact retained values outside `state.sqlite` live as immutable
content-addressed files under `content/`. Galatea durably writes and verifies a
content file before committing its database reference. Publication and
collection use one store-owned exclusion rule. A file becomes collectible only
after it is unreachable at that boundary, protecting files being published or
referenced by a concurrent commit. A referenced file that is missing or has the
wrong digest makes recovery fail visibly.

Collection is a bounded mechanical pass. It removes unreferenced content
values and catalog entries in one store transaction, then removes their files
only after rechecking the catalog under the same store writer boundary. A later
pass also removes bounded crash orphans. It does not summarize content or
decide what is important.

Opening a store validates the exact tables, indexes, constraints, integrity,
and foreign keys. The structure is the schema. Galatea accepts the matching
structure and leaves a different or malformed store unchanged. A store backup
consists of a consistent database snapshot and the content it references.
Backup creation pins that content until it is copied.
Restore keeps the agent and operation identities and validates all references
before any external IO. The artifact contains `manifest.json`, `state.sqlite`,
and the exact cataloged files under `content/`. Restore accepts only that exact
layout and schema. It publishes a private validated copy
atomically and fences any dispatcher state that was active in the snapshot.

The manifest has exactly `format`, `agent_id`, `database`, and `content`.
`format` is fixed to `galatea.agent-backup`. Restore validates this exact
manifest shape and database structure before publication.

`views/profile.md`, `views/goals.md`, and `views/memory.md` are generated from
`state.sqlite`. Each file identifies itself as non-authoritative and is replaced
atomically. An accepted semantic transition attempts to refresh all three, and
an explicit rebuild can restore deleted or edited files. Projection failure does
not change the committed state. Reads ignore `views/` completely. A requested
edit enters through an ordinary event and accepted transition; direct file edits
leave agent state unchanged.

SQLite may serialize short local commits; model calls, tool execution, and
independent threads may still run concurrently.

## Persistence

Any input, including a message, startup, reminder delivery, or operation
change, becomes a pending event only after the runtime assigns a stable event
identity and source, binds them to the exact content, reserves capacity, and
durably records it. An external producer is acknowledged only after that
commit. For input that may be redelivered, the deduplication key is the
producer's upstream identity plus the runtime-owned identities of its
interface, channel, and any authenticated principal. Repeating that key with
the same content returns the existing admission; changing the content is a
conflict.

Each model call, action, reminder, and reminder occurrence also has a stable
identity. Before model IO, the runtime records the call and its exact context
without accepting the event. The store's current dispatcher authorizes one
recorded attempt; only that dispatcher may send it to the provider. The attempt
binds the provider, account, model, transport, credential, dispatcher generation,
and exact live-restriction revision and policy digest.

After model IO, the runtime stores the bounded provider observation before it
decodes a proposal. The OpenAI Chat, Anthropic, OpenAI Responses, and
standard/Lite ChatGPT bridges bind that observation to the call and both
authority and wire provider bindings. They retain normalized usage and
termination, native response parts, and opaque provider artifacts. A response
for another call or binding is refused. Output-limited text remains evidence
and never becomes a partial reply. The dispatcher send lease remains held
until the provider outcome is durable. An adapter exception inside that
boundary is recorded as lost, not as a proven failure.

Provider-native assistant content projects to one reply action. Configured
external tool calls keep their native name and arguments, while the host
resolves the exact host-owned offered contract. Reserved one-purpose
`galatea_*` calls project state changes or an offered internal continuation.
Every projected part is validated and committed in the same transition.

A validated proposal commits one transaction that accepts the event, records
the state changes and action intents, closes the model call, and advances the
affected revisions. Actions start only after that commit.

The scheduler arbitrates a bounded snapshot of event, action, reminder,
and recovery source records. It persists one selected turn, a category cursor,
and one finite-sweep cursor per category; it does not duplicate the source
records. Each turn advances one item or records its exact bounded blocker.
Items appended during a category sweep wait for the next sweep, so neither a
repeated head nor a growing tail can starve stable eligible work. A blocker
applies to one source version, and an optional retry time keeps that version
ineligible until it is due.

Completed scheduler turns are removed after their last reminder reference is
released. A blocker is removed when its durable source disappears or changes
version. Candidate page bounds carry only the candidates within that page.

Only the current dispatcher generation may mutate scheduler state. A restart
recovers the exact selected turn before rebuilding candidates, then continues
from the persisted fairness position. With no due, unblocked candidate, the
scheduler creates no turn.

Before accepting the proposal, the runtime verifies that the resulting required
profile, goal identities, open work, and decision instructions can still fit a
minimum next context. It also preserves capacity reserved for response,
failure, uncertainty, and recovery records.

Before external action IO, the current dispatcher validates the exact action
and, under the shared restriction boundary, its current authority. It durably
authorizes one attempt and reserves capacity for success, failure, or
uncertainty. Its observation or uncertainty, status change, and any event
requiring another decision are committed together.

Reply delivery follows this same action-attempt journal. A delivered reply is
a terminal returned invocation. A timeout or lost adapter response is an
uncertain invocation that requires proof before retry. These delivery
observations are silent mechanical records and keep the agent from answering
its own output.

The store keeps logical storage separate from external quotas. Logical
storage distinguishes pending input, retained records, open-result reserves,
and protected next-decision capacity. External balances distinguish consumed,
ordinary-reserved, and recovery-reserved disclosure, time, retry, and spend.
Every model or tool reservation names its exact attempt. A known observation
releases unused capacity; an unknown outcome settles at the stored worst case
before another attempt is admitted.

The exact model context exposes the revision of every current value it may
change. A proposal that changes or retires an existing value must name that
revision; a new goal or memory item receives a fresh runtime identity. Every
commit also checks all revisions it read. Blind or stale changes are rejected,
leaving the event pending for a new decision from current state.

## History

History records accepted events, committed transitions, actions, and
observations in durable order. Each record keeps:

- a stable identity;
- a unique durable position and recorded time;
- a thread identity when applicable;
- source;
- kind;
- a revisioned detail containing exact content, an exact empty value, a content
  reference, or an explicit unavailable disposition.

Source is runtime-owned provenance. It identifies the observing adapter and
channel and, when available, the authenticated principal and assurance the
adapter established. A display name or identity asserted inside content remains
part of that content.

History includes messages, replies, explicit state updates, tool calls, tool
results, reminder deliveries, and visible failures. Operational diagnostics
that cannot affect decisions or recovery may remain outside agent state.

The order records commits. It does not imply causality between independent
threads.

A compact admission record remains for every admitted input even if retention
later removes its detailed content or result. A repeated identity returns the
existing status and any retained result; compacted detail is explicitly
unavailable. It never creates a second logical event.

History need not remain in model context or retain full detail forever.
Compaction is an explicit state change and may retire detail only after no
current view, pending event, open operation, active reminder, other recorded
model-call context, recovery record, or retained goal or memory evidence
depends on it. The model call committing the retirement closes atomically with
that transition. The committed change retains the event identity, source,
kind, time, and the fact that detail is unavailable. The runtime may then
collect exact content that no retained record references. A summary never
silently replaces removed detail.

Compaction names the expected revision of each history detail. A stale detail
rejects the whole transition. Accepted retirement advances that revision, so
concurrent context construction and repeated retirement cannot silently
overwrite each other.

## Threads

A thread has a stable identity. It owns one ordered event stream, a default
working directory, and its open operations. It does not own the agent's
profile, goals, or memory, which are shared by all threads.

A thread is visible as active while it has due or in-progress work. Capacity
guards admitted and in-progress streams. A due reminder that cannot acquire a
slot remains visible and is retried; it is never dropped. Otherwise the thread
identity, event position, and working directory remain without consuming a
slot, and future input or a reminder can resume it.

Opening the same agent and selecting a thread resumes the same conversation or
work stream. Recovery first restores the whole agent and its unfinished work;
the next model context then selects the current shared state, bounded thread
history candidates, unresolved operations, and the event that caused the
thread to run.

A session names the temporary lifetime of a process, provider conversation, or
running tool. Each model frame names its logical turn. Current semantic frames
derive that identity from the active user event. Target frames derive it from
the runtime-owned event identity, so different threads cannot share ChatGPT
turn state. Provider continuation may be reused within that boundary, but
losing or replacing it does not lose the thread. A resumed thread uses the
agent's current profile, goals, and memory; exact earlier model-call contexts
remain recorded while their calls are retained.

A thread accepts events in durable order and has at most one model decision in
progress. Only its earliest pending event may start that decision. Different
threads may overlap; revision checks prevent one from silently overwriting
shared state changed by another. Rejecting a stale decision closes that attempt
but leaves its event at the FIFO head for a new decision from current state.

A proposal may request one bounded internal continuation action for its thread.
The resulting event's identity is derived from the committed transition, so
recovery cannot create a duplicate. Each scheduling turn advances one bounded
eligible event, action, reminder delivery, or recovery obligation, or records
its blocker. Work becomes eligible when it is due and unblocked. Work on one
item cannot consume every turn while another remains eligible. After a
revision conflict, the event keeps its durable position and becomes eligible
again from current state.

## Reminders

A reminder retains bounded content, its accepted schedule, and a reference to
the thread and history position that created it. The runtime assigns its stable
identity and source.

When due, a reminder occurrence becomes an ordinary sourced input in its
originating thread. Admitting that input consumes a one-time reminder. A
recurring reminder stores its next sequence and resolved UTC instant before the
occurrence is eligible. Once recorded, that instant remains fixed.

At most one occurrence per reminder remains pending. Later due sequences are
retained as one exact range until the pending input is accepted. Creation and
cancellation write their effect with an atomic action-keyed command result, so
recovery can settle without repeating the command. Cancellation removes future
eligibility but retains admitted inputs and occurrence history. The full
schedule and recovery rules are defined by the
[reminder tools](tool-interface.md#reminders).

## Profile, Goals, and Memory

Profile, goals, and memory are current views updated by explicit state changes
in accepted transitions.

- The profile is included in every model call for the persistent agent. A
  [scratch subagent](subagents.md#scratch-subagents) gets a separate context
  built from explicitly selected material.
- Every such call includes current goal identities and a bounded selection of
  goal content.
- Memory candidates are selected by a declared bounded policy, exact reference,
  or agent pinning.

The agent may propose updating its profile and creating, updating, or retiring
goals and memory. Existing values use the revision rule under
[Persistence](#persistence). The accepted transition records the change and
keeps the earlier event in history.

Relationship memory should distinguish direct statements, observations, and
inferences. Each inference keeps its confidence and uncertainty.

Pinning makes an item a preferred context candidate. It cannot override the
context limit. Profile and goals must remain compact enough to form an honest
minimum context.

## Exact Content

Galatea retains exact bytes only when they belong to accepted history, are
needed to recover unfinished work, or are explicitly retained for later
recall. A working-directory file enters the store only through one of these
retention conditions.

Bounded retained content may remain inline in `state.sqlite`. Otherwise its
exact bytes live under `content/` and state holds a content reference. The
reference identifies bytes by digest, media type, and length and may carry a
bounded preview. A preview, summary, OCR result, or transcription never
impersonates the original content.

Tool and model results remain sourced. Retention proves only that bytes were
observed; their claims require separate evaluation.

## Recall and Status

`recall` searches retained history, memory, and content. It may filter by
text, source, kind, identity, or time. Bounded results include a continuation
cursor when more matches remain.

The first page fixes high-water positions for history, memory, and content.
Continuation follows those positions in canonical scope order. A row assigned
a later position cannot enter the old search or displace an earlier retained
row. The opaque cursor is bound to the exact filter. Current memory may still be
revised or retired between pages; each page reports the retained state it read.
Stable `history_position`, `memory_position`, and `content_position` values are
monotonic and are not semantic identities.

Each result keeps bounded source evidence and reports `exact`, `reference`,
`summary`, or `unavailable`. Available values also expose a stable
`content_identity`. Delivery is separately inline, by reference, or
unavailable. Result-capacity pressure reduces the page before omitting the
single remaining value behind that explicit reference.

`status` reports a bounded current profile view and goal identities, active
threads with their event positions and working directories, pending events,
the latest accepted event, recorded and rejected model calls, undispatched and
open actions, uncertain outcomes, effects that may still run, exhausted
recovery, active reminders, current scheduler blockers, offered tools, and
storage, disclosure, time, retry, and spend balances. Rejected calls include
their bounded failure or rejection reason. Every list reports its total and
truncation.

Recall answers “what happened or was remembered?” Status answers “what is
happening now?”

## Summaries and Search

A summary is editable memory with exact source references, a stated scope, and
known omissions. It helps later decisions but does not replace exact content
when exact content matters.

Text indexes, embeddings, and relevance scores only find candidates. They do
not change stored content, decide truth, or hide incomplete indexing.

The agent may revise a summary after learning more. Revision does not erase the
earlier summary or its effect on earlier decisions.

## Model Context

Before each model call, the context builder selects a bounded view containing:

- the decision and proposal format;
- the thread identity, event position, working directory, current profile, and
  triggering event;
- current goal identities, open operations, capabilities, and limits required
  by the context contract;
- bounded sourced candidates from goal content, history, and memory;
- each omitted kind, its known range and count, and any available continuation
  path.

Capability and limit inputs are current projections. Synchronization retains
the identities in the active contract. Open-operation inputs remain until
their owning action settles because they are durable recovery obligations.

Selected prior inputs, accepted model outputs, and action results from the
thread keep their recorded order and sources. Candidates from other threads
remain explicitly sourced. The triggering event follows them. An adapter may
resend this sequence or use provider continuation only when it preserves the
same logical context.

Selection is read-only and follows a declared bounded policy. The policy and
its completeness metadata are inspectable. It does not change state, decide
truth, or claim semantic relevance or materiality; the model judges the
presented candidates and omissions. If it cannot form a valid context within
the limits, the call does not start and the reason remains visible.

The context records its selection mode and measurement-policy version. Each
declared candidate kind has a bounded page, even when that page is empty. The
complete revision set covers the thread, capabilities, required current items,
and every materialized current-state candidate considered by selection.
Unloaded remainder metadata carries no invented revision.

Persisting a summary or other semantic compaction changes state and therefore
uses the ordinary transition. A later call may use another model, retrieval
result, or context without changing earlier history.

Every included value keeps its source and kind. Profile and tool definitions
remain structurally separate from messages, model output, memory, files, and
tool results. This reduces accidental relabeling but cannot guarantee model
obedience.

The model-call record identifies the exact context and provider interaction.
Recovery uses that record and never reconstructs an old call from current
state.

## Self-Inspection

Every state item and tool definition Galatea supplies to the model keeps its
source and is inspectable by the agent. This includes profile, goals, memory,
threads, history, pending events, open operations, active reminders, omissions,
and current capabilities and limits.

It cannot inspect model weights, provider internals, hidden host secrets, or
fully explain why a model generated a particular thought. The runtime reports
these limits explicitly.

## Recovery

Recovery starts from the last committed transition. An incomplete local
transaction changes nothing. Recovery validates the database, content
references, current views, pending events, thread positions, resource
accounting, open operations, and active reminders before another model
decision.

An unaccepted event remains pending. A rejected or uncommitted proposal changes
no state. Recovery reconnects or reconciles the recorded model or action
attempt; that attempt remains the sole recovery target. Recovery reuses
completed results. Retrying an uncertain invocation or effect that may still
run requires adapter evidence that doing so is safe. A due reminder occurrence
creates one logical input; retries reuse its identity.

An unrecoverable model response produces no proposal. Before another attempt,
Galatea retains the possible provider work and settles the first attempt's
reserved disclosure and spend at their known or worst-case amounts.

Generated views, indexes, and caches may be rebuilt from retained state.
Recovery never invents a missing result or replaces exact content with a
summary.

Context construction loads bounded metadata and selected content. Restarting
does not require loading all retained history into memory.
