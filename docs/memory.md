# State, History, and Context

## Current State

Galatea stores one typed `AgentState` snapshot containing the agent identity,
default thread identity, and `CurrentViews`:

```fsharp
type CurrentViews =
    internal
        { profileValue: Profile
          goalValues: Map<GoalId, Goal>
          memoryValues: Map<MemoryItemId, Memory> }
```

Profile, goals, and memories are shared by the agent. Each thread has its own
identity, turn, working directory, events, and projected history. Scratch
subagents use ordinary child threads but receive an isolated empty goal and
memory view when their model context is built.

Opening a session validates thread and current-view counts against active
configuration. The `state` table stores shared views, their transaction
revision, causal and publication position allocators, and durable scheduler
cursors. The `threads` table stores each thread context and its own revision.

## State Effects

Core recognizes these current-state effects:

- `ReplaceProfile` replaces profile content;
- `CreateGoal` creates an active goal with a derived identity;
- `ReviseGoal` replaces one goal's content;
- `ChangeGoalStatus` changes one goal's typed status;
- `CreateMemory` creates a memory with a derived identity;
- `ReviseMemory` replaces one memory body;
- `SetMemoryPin` changes context priority;
- `RetireMemory` removes one memory from the current view.

Core validates the complete decision before Runtime writes it. Identity lookup,
collection capacity, capability checks, and conflicting mutations are resolved
together. Runtime then checks exact content and evidence references in the
commit transaction. A successful decision advances its thread snapshot and
revision. It writes a new shared snapshot only when a state effect changes the
current views. All effect operations commit in the same transaction.

The settled operation remains a causal history row after a current value
changes. Current views answer “what is true now”; history answers “which
committed fact produced it.”

## Goals

A goal contains a stable identity, content, and one status:

```fsharp
type GoalStatus =
    | Active
    | Deferred of reason
    | Completed of reason * evidence
    | Retired of reason
```

Completion evidence contains one or more unique references to an event,
history fact, or content digest. Current evidence references also protect old
detail from retention.

A history identity carries its source record kind and typed event, operation,
or observation identity. Runtime can therefore validate an evidence reference
directly against its owning causal row.

## Memories

A memory contains a stable identity, a body, and a pin:

```fsharp
type MemoryKind =
    | Note
    | DirectStatement
    | Observation
    | Inference of confidence * uncertainty
    | Summary of scope * knownOmissions

type MemoryPin =
    | Unpinned
    | Pinned
```

Every memory body has nonempty evidence and typed content. Inference confidence
is from 0 through 1 and includes explicit uncertainty. A summary records scope
and known omissions. Pinning changes context selection order while retaining
the same body and evidence.

## Content

State and event content is a nonempty list of typed parts:

```fsharp
type AgentContent =
    | Text of ExactText
    | Media of ExactContentRef
    | Reference of ExactContentRef
```

`ExactText` validates UTF-8 and records byte length. A content reference carries
a digest, media type, byte length, and optional bounded preview. Content limits
bound part count, inline bytes, referenced bytes, and preview bytes.

Referenced bytes live under `store/content/<digest>`. Publication writes and
synchronizes the file, verifies its digest, and inserts matching
`content_objects` metadata. Reads compare reference, metadata, file length, and
digest before returning bytes.

## Events

An event is a typed reason for one model decision:

```fsharp
type EventKind =
    | Input
    | Startup
    | Reminder
    | OperationChange
    | Continuation
```

Each event carries an identity, thread, source, kind, and bounded content. Input
adapters supply named sources. Peer and subagent events include authenticated
principals. Reminder, continuation, and operation-result events derive stable
identities from committed parents.

An event moves from `Ready` to `Running` when its model operation is created,
then to `Settled` in the atomic decision commit. An explicit model refusal or
failure settles that model operation and returns the event to `Ready`. An
unknown result records the attempt as `Unknown`, leaves the event `Running`,
and returns the same repeatable model operation to `Ready` for another attempt.

External admission deduplicates by stable identity, source, kind, thread, and
payload digest before checking pending-event capacity. An exact retry returns
the existing event. A reused identity with different meaning is a conflict.
Startup, continuation, reminder, and operation-result events use internal
admission because they record lifecycle or already committed work.

## History Projection

History is read from durable rows rather than copied into another table. For
the selected thread, Runtime projects:

- settled input, startup, reminder, and continuation events;
- every committed effect operation;
- observations of those effect operations.

Each `HistoryCandidate` has a derived identity, global position, timestamp,
typed source, typed kind, and one detail state:

- `Available` carries exact retained content;
- `Empty` records an intentionally content-free fact;
- `Unavailable` records a retained causal fact whose old payload detail was
  compacted.

State effects project as state changes. Replies project as agent messages. Tool
requests, reminders, cancellations, and continuations project as operations.
Returned results project as observations; refused, failed, and unknown results
project as failures.

An `OperationChange` event is represented by its observation after the event
settles. This keeps one causal fact in model-visible history while still using
the event to trigger a decision.

## Context Selection

`AgentContext.build` combines current state, one event, capabilities, and a
bounded history window. Required context contains:

- runtime instruction and decision format;
- selected thread;
- current profile;
- triggering event;
- exact effect capabilities.

The remaining byte budget is filled in this order:

1. goals in stable identity order;
2. the most recent selected history facts, retained in chronological order;
3. memories, with pinned values before unpinned values.

`max_history_facts` limits rows considered from SQLite. `max_context_bytes`
limits the estimated complete context. The result reports omitted goal,
history, and memory counts. Required material must fit before the context is
constructed.

The provider bridge renders the typed context into protocol-neutral messages.
It preserves positions, content references, thread metadata, capabilities,
sources, and omission counts.

## Status

The always-published `status` tool reads a bounded current snapshot. Its result
contains:

- agent and state identity;
- profile, goals, memories, and threads;
- counts by event, operation, attempt, and observation state;
- pending events and open operations;
- used and maximum pending-event, active-operation, and reminder capacity;
- retained content count and offered tool names.

Large results first reduce item detail while preserving totals and capacity.
`status` is a repeatable read and uses the ordinary tool operation lifecycle.

## Recall

The always-published `recall` tool searches three scopes:

| scope | contents |
|---|---|
| `history` | the selected thread's projected durable history |
| `memory` | current agent memories |
| `content` | retained content metadata and exact references |

Filters select case-insensitive text, exact source, kind, identity, and inclusive
recorded-time bounds. Results report `exact`, `reference`, or `unavailable`
exactness. A content item returns its digest reference; retained history and
memory may return inline typed content.

Pagination tokens bind the original filter to the settled-event publication
ceiling, the operation and observation insertion ceilings, one shared-state revision,
and one monotonic content position. New work therefore enters a later search
rather than changing the current page sequence. Page size is reduced when
needed to fit the result content bound.

## Retention

`retained_history_positions` defines the recent global-position window for
settled payload detail. Bounded compaction passes clear eligible payload bytes
outside that window while retaining identity, position, source metadata, kind,
state or outcome, and payload digest.

Compaction protects:

- event and history details referenced by current goal or memory evidence;
- every unsettled event or operation;
- operations with running attempts;
- model contexts whose child operations remain unsettled;
- observations whose derived events remain unsettled;
- active subagent handles and their operation ancestry.

Stable payload digests keep admission deduplication valid after detail
compaction. History and recall expose compacted facts as `unavailable` rather
than inventing content.

After the database pass, Runtime removes unreferenced `content_objects`, their
digest files, orphan digest files, and recognized crash staging files. Each pass
has row, scan, object, and file bounds. The host runs a pass after recovery and
before a clean close.

## Generated Views

Runtime projects current state into:

```text
store/views/profile.md
store/views/goals.md
store/views/memory.md
```

Each file identifies itself as generated from `agent.sqlite`. State commits and
store restore request a rebuild. Each output is staged, synchronized, and
replaced as one file. The files are readable exports; store state remains the
source used by the loop. `AgentViews.rebuild` provides an explicit rebuild and
reports filesystem failures to its caller.
