# State, History, and Context

## Current State

Galatea stores one typed `AgentState` containing the agent identity, default
thread identity, and `CurrentViews`:

```fsharp
type CurrentViews =
    internal
        { profileValue: Profile
          goalValues: Map<GoalId, Goal>
          memoryValues: Map<MemoryItemId, Memory> }
```

The profile, goals, and memories are shared by regular threads. Each thread has
its own identity, turn, working directory, revision, Events, and projected
history. A scratch thread receives an isolated context with empty shared goal
and memory views.

The `state` row stores the current shared snapshot, revision, global position
allocator, and update time. The `threads` table stores one current context and
revision per thread. Opening a store validates both the typed payloads and the
configured view limits.

## State Changes

Core defines these current-state transitions:

- `ReplaceProfile` replaces the profile content;
- `CreateGoal` creates an active goal with a derived identity;
- `ReviseGoal` replaces one goal's content;
- `ChangeGoalStatus` changes one goal's status;
- `CreateMemory` creates a memory with a derived identity;
- `ReviseMemory` replaces one memory body;
- `SetMemoryPin` changes context priority;
- `RetireMemory` removes one memory from the current view.

`DecisionBasis` records the revisions required by the proposed changes. Core
validates the complete Decision first. Runtime checks those revisions and every
referenced content object in the commit transaction. Unrelated state changes
remain intact because the basis names the exact values it depends on.

The Decision, revised current state, capability Operations, and optional
continuation commit atomically. Causal Events, Operations, and Attempts remain
in history after current values change. Current views answer what is true now;
history answers which committed facts led there.

## Goals and Memories

A goal has a stable identity, content, and one status:

```fsharp
type GoalStatus =
    | Active
    | Deferred of reason
    | Completed of reason * evidence
    | Retired of reason
```

Completion evidence contains unique references to Events, history records, or
content digests. Active and deferred goals occupy current-goal capacity.
Completion and retirement preserve their causal transition while releasing
that capacity.

A memory has a stable identity, typed body, evidence, and pin:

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

An inference records confidence from 0 through 1 and explicit uncertainty. A
summary records its scope and known omissions. Pinning changes deterministic
context priority without replacing the body or its evidence.

## Content

Semantic content is a bounded, non-empty `AgentContent` containing typed parts:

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
bytes, and preview bytes.

Referenced bytes live under `store/content/<digest>`. Publication stages and
synchronizes the file, verifies its digest, then inserts matching
`content_objects` metadata. Reads verify the requested reference, metadata,
file length, and digest before returning bytes.

## Events and Progress

An Event is an immutable reason for one model Decision:

```fsharp
[<RequireQualifiedAccess>]
type EventKind =
    | Input
    | Startup
    | Reminder
    | CapabilityResult
    | Continuation
```

Every Event carries a stable identity, thread, source, kind, content digest,
and optional retained payload. Input adapters supply named sources and optional
authenticated principals. Derived Events use identities computed from their
committed parent.

Admission writes an Event and its model Operation together. The model
Operation state derives the Event's view:

| model Operation | Event progress |
|---|---|
| `Open` | pending |
| `Blocked` | blocked |
| `Settled` | handled |

External admission deduplicates by Event identity, thread, source, kind, and
payload digest before checking pending capacity. An exact retry returns the
existing Event; a collision with different meaning fails.

## History Projection

History is projected directly from the three causal records:

- settled Events that carry user or derived input;
- committed capability Operations;
- terminal capability Attempts and their outcomes.

Each `HistoryCandidate` has a typed identity, global position, timestamp,
source, kind, and one detail state:

- `Available` carries retained exact content;
- `Empty` records a content-free fact;
- `Unavailable` records a causal fact whose detail cannot be resolved.

Reply Operations project as agent replies. Other capability Operations project
as requests. Returned Attempts project as results; refused, failed, retry, and
indeterminate Attempts project as failures with their bounded problem. A
capability-result Event triggers the next Decision, while the causal Attempt is
the corresponding result fact in model-visible history.

Global positions give a deterministic order across record kinds without a
separate history table.

## Model Context

`AgentContext.build` combines one triggering Event with current state,
capabilities, and a bounded history window. Required context contains:

- the runtime instruction and Decision format;
- the selected thread and profile;
- the triggering Event;
- the exact allowed state changes and capability contracts.

The remaining byte budget is filled in this order:

1. goals in stable identity order;
2. the newest selected history facts, presented chronologically;
3. memories, pinned before unpinned.

`max_history_facts` limits candidate rows read from SQLite.
`max_context_bytes` limits the estimated complete context. Omission descriptors
report exact omitted counts and stable recall selectors. Required material is
validated before an Event is accepted as pending.

The provider bridge renders the typed context into protocol-neutral messages.
It preserves positions, references, thread metadata, capability contracts,
sources, and omission counts.

## Status and Recall

The always-published `status` tool returns a bounded snapshot with:

- agent identity, state revision, profile, goals, memories, and threads;
- Event progress counts;
- Operation and Attempt state counts;
- pending Events and open Operations;
- pending-Event, active-Operation, reminder, and content-object usage;
- the offered tool names.

Large results reduce item detail while preserving totals and capacities.

The always-published `recall` tool searches three scopes:

| scope | content |
|---|---|
| `history` | projected history for the selected thread |
| `memory` | current memories |
| `content` | retained content metadata and exact references |

Filters select text, source, kind, identity, and inclusive recorded-time bounds.
Each result reports `exact`, `reference`, or `unavailable`. Pagination tokens
bind the filter to a fixed history position, shared-state revision, and content
position. New commits therefore appear in a later search instead of changing
the current page sequence.

## Retention

Event and capability-Operation payloads remain available by default. Setting
`max_history_bytes` enables bounded retirement passes. A pass counts retained
payload bytes and clears the oldest eligible detail until the configured budget
is met or its scan and mutation bounds are reached.

The pass protects:

- facts referenced by current memory evidence;
- every unsettled Event and Operation;
- running Attempts and their Operation ancestry;
- model context required by unsettled child Operations;
- active scratch-subagent handles and their ancestry.

Stable identities, positions, source metadata, lifecycle, outcomes, and payload
digests remain durable. History and recall expose retired detail as
`unavailable`.

After the database pass, Runtime removes unreferenced `content_objects`, their
digest files, orphan digest files, and recognized staging files. Database
mutations, ancestry expansion, content scanning, and file cleanup all have
per-pass bounds. The host runs retention after recovery and before a clean
close.

## Generated Views

Runtime projects the current shared state to:

```text
store/views/profile.md
store/views/goals.md
store/views/memory.md
```

Each file identifies `agent.sqlite` as its source. A state commit or restore
requests a rebuild. Each file is staged, synchronized, and replaced as one
unit. The views are readable exports; the loop reads SQLite.
