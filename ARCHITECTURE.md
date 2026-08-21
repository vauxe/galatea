# Architecture

This document defines Galatea's intended design. [README.md](README.md) and the
subsystem notes under `docs/` describe the current checkout.

## Goal

Galatea is a persistent agent that uses its environment and tools to solve
long, complex tasks. The kernel must provide:

- continuity across calls, failures, and process restarts;
- bounded model context without loss of authoritative state;
- recoverable external effects with explicit uncertainty;
- concurrent external waits and short, ordered commits;
- new capabilities without feature-specific persistence;
- explicit authority and source identity.

Simplicity is an invariant. A boundary must enforce a rule. A table must own a
fact with an independent identity, cardinality, or lifecycle. Query needs
justify indexes, not feature tables.

## Ownership

| responsibility | owns |
|---|---|
| Core | semantic types, context construction, decision validation, and pure transitions |
| Runtime | durable order, claims, scheduling, attempts, recovery, capacity, and persistence |
| Adapters | models, tools, MCP, files, processes, peers, credentials, and user I/O |

The responsibility split is the invariant. One F# project per responsibility
makes violations compile-time errors:

```text
Galatea.App -> Galatea.Runtime -> Galatea.Core
             Galatea.App -----> Galatea.Core
```

Core has no database or protocol dependency. Runtime knows one capability
lifecycle, not individual tools. App translates each external protocol once and
registers it. Extra facades require another invariant.

## Core Contract

```fsharp
type Decision =
    { changes: StateChange list
      calls: CapabilityCall list
      control: Control option }
```

Profile, goal, and memory updates are typed `StateChange` values. Replies,
reminders, tools, peers, and subagents are capability calls. `Control` requests
another turn without pretending that external I/O occurred.

Each model context carries the exact allowed state-change kinds and capability
contracts. Core validates the returned Decision against that same set, current
revisions, limits, duplicate targets, and conflicting changes.

One Decision commits as a unit. Its changes and call intents either all become
durable or none do. Calls in one Decision are independent. Their order defines
stable identities and presentation order. A dependent call waits for a result
Event and a later Decision.

## Failure Contract

Every handled failure has one owning boundary and remains visible as a returned
problem, a durable lifecycle or content state, or a bounded operational
diagnostic. The owning boundary preserves the known invocation outcome. It
acknowledges only committed work and replays an uncertain external effect only
when its stored policy permits it.

Before external I/O, an unproved precondition, authority, identity, capacity,
or durable claim closes that path without a partial commit. After external I/O
may have begun, an inconclusive outcome becomes `Indeterminate`. Failure to
retain or later read returned content changes its content view, not the
invocation outcome.

Operational diagnostics cover rejected late completions and best-effort
cleanup. They are bounded, carry the relevant stable identity, and do not
change semantic state.

## Durable Work

Galatea uses three causal records:

| record | meaning |
|---|---|
| Event | a sourced reason for a model Decision |
| Operation | one durable semantic intent |
| Attempt | one physical execution or reconciliation of an Operation |

External Event identities are scoped by their authenticated or named source.
Derived identities come from committed parents. Repeating the same identity,
source, kind, and payload digest finds the existing fact; changing any value is
a conflict.

External ingress acknowledges success only after the Event, its source, and its
admission accounting are durably committed. A failure before that commit stays
retryable under the same identity.

Each Event owns one model Operation derived from the Event identity. That
Operation means “decide this Event.” A model Attempt stores the exact Snapshot
used for one provider call. A stale response adds another Attempt to the same
Operation.

Operations accepted from a Decision derive from its model Attempt and their
ordinal. A capability Operation stores its exact request and, when it uses a
shared stateful resource, one adapter-derived exclusive resource key. Each
Operation may owe at most one outstanding future Event. Independent later
obligations use child Operations, so capacity and recovery need no
feature-specific protocol.

The loop is:

```text
Event
  -> candidate Snapshot
  -> atomic claim: verify Snapshot, claim Operation, store running Attempt
  -> external call
  -> atomic completion: store terminal Attempt and apply the Decision
     or transition the Operation
  -> child Operations and result Events
```

One process holds the store's owner fence for its whole scheduling and recovery
run. A restricted inbox may admit external Events, but it cannot claim work or
recover Attempts. Startup recovery begins only after acquiring the owner fence.

Claiming uses a conditional state change in one SQLite transaction. A failed
compare-and-set means another worker owns the work. Constraints allow one
running Attempt per Operation, one running model Operation per thread, and one
running Operation per exclusive resource key. Runtime commits before external
I/O and holds no transaction while waiting. Independent threads and calls may
wait concurrently under worker bounds.

A returned model Decision has one disposition stored beside its Attempt
completion:

- `Applied` completes the Attempt, Event, and model Operation, applies state,
  and inserts ordered child Operations in one transaction;
- `Rejected` completes the Attempt with a bounded problem and retries the same
  model Operation at `ready_at`;
- `Stale` completes the Attempt and retries that Operation with a fresh
  Snapshot.

The Event remains owned by its model Operation until `Applied`. Retry context
includes the last relevant problem. Exhausting the Attempt bound moves the
Operation to `Blocked`, visible to status and explicit operator action.
Non-returned model outcomes have no Decision disposition and requeue or block
that same Operation under the model retry policy.

Runtime races every handler against the Attempt deadline. A deadline completes
the Attempt with the boundary's known outcome or `Indeterminate` and releases
the worker; it does not claim that physical work stopped. A later handler return
commits only while that exact Attempt is still Running. Otherwise its
compare-and-set fails, the return cannot change state or trigger replay, and
Runtime emits a bounded diagnostic tied to that Attempt.

A deadline releases the worker, not an exclusive resource key, while physical
work may continue. The uncertain Operation keeps that key across recovery until
the adapter or a reconciliation Attempt proves termination, or until an
adapter-guaranteed survivor bound expires.

## Outcomes and Content

Models and tools use the same outcome algebra:

```fsharp
type NonReturn =
    | Refused of Problem
    | Failed of Problem
    | RetryAfter of Instant * Problem
    | Indeterminate of Problem

type CallResult<'output> =
    | Returned of 'output
    | NotReturned of NonReturn

type ToolOutput =
    | Acknowledged
    | Produced of StateContent

type StoredOutput =
    | NoOutput
    | Content of ContentId
    | Missing of ContentProblem

type AttemptCompletion = CallResult<StoredOutput>

type ContentView<'value> =
    | NoContent
    | Available of 'value
    | Unavailable of ContentProblem
```

A model returns `CallResult<Decision>` and a tool returns
`CallResult<ToolOutput>`. A returned model call therefore always has a Decision.
Runtime publishes returned bytes and stores one immutable `AttemptCompletion`.
Reads resolve its content identity into a `ContentView`.

Outcome records what happened to the invocation. Content view records whether
its bytes can be read now. Compaction, corruption, or external deletion may
change the view; they do not change the stored outcome or content identity.
Replay uses the outcome and replay policy.

`Refused` means the request was not accepted. `Failed` is conclusive.
`RetryAfter` supplies the earliest retry time. `Indeterminate` is reserved for
an unknown external effect. Adapters classify `NonReturn` at the boundary that
knows its meaning. Problems and diagnostics are bounded.

## Scheduling, Recovery, and Capacity

Ready Events and Operations have a monotonic position and `ready_at`. Each
worker class claims its oldest eligible work. Backoff updates `ready_at`;
durable positions provide fairness across restarts without sweep cursors.

Each Operation has a bounded Attempt count. Every execution and reconciliation
gets a new Attempt. Interrupted repeatable work may retry after backoff.
At-most-once work with an indeterminate outcome waits for reconciliation or
explicit judgment.

For capability work, `Returned`, `Refused`, and `Failed` settle the Operation.
`RetryAfter` requeues it at the supplied instant, and `Indeterminate` follows
replay policy. Completion and any required result Event commit together.

The running Attempt is durable before the effect. If completion cannot be
stored, recovery still finds that running Attempt and records uncertainty after
storage is available. Logical quotas cannot promise that a filesystem will
accept a future write.

Pending Events and reserved Event slots share one hard capacity. An Operation
that owes an Event reserves one slot before execution. Admission converts the
reservation into the pending Event. External input uses only unreserved slots,
and stable-identity deduplication runs before the capacity check.

Operation admission also reserves one fixed completion envelope for terminal
metadata and a bounded result notification. Returned content uses the available
content-byte budget rather than reserving its worst case. If it does not fit,
completion stores `Missing` with a capacity reason inside the reserved envelope
while keeping the original outcome and replay decision.

A reminder Operation reserves its next due Event and rearms a recurrence when
another slot is available. Starting a scratch subagent creates a separate child
terminal Operation before its runner starts. Its immediate result and terminal
report therefore use ordinary one-Event obligations.

Decision admission checks state, Operations, completion envelopes, Event
reservations, and content limits in one transaction. An over-capacity Decision
commits no partial state or calls.

## Context and Capabilities

The profile, each goal, each memory item, and each thread context have their own
revision. A Snapshot records the revisions of the values it selected and the
expected revisions of mutation targets. The apply transaction rechecks that
exact set, then applies the validated changes to the current stored values.
Changes committed after the Snapshot remain intact when they are outside that
set.

Main context uses shared semantic state. Scratch context uses its configured
instruction, explicit material, child history, and selected tools. Its allowed
shared-change set is empty, so Core rejects direct parent-state mutation. The
parent receives one terminal Event; status and steering are explicit calls.

Context always includes the triggering Event, thread, instruction, exact
allowed changes and capabilities, and dependency token. Optional goals, recent
history, and memory fill the remaining byte budget in deterministic order.
Omission counts describe material outside the window.

Every omitted set includes stable identities or ranges and a bounded recall
path. That recall capability is part of the minimum context and uses the same
thread and state authority, so retained facts remain reachable without entering
every Snapshot.

Configuration activation, Event admission, and Decision admission each verify
that their required material fits an honest minimum Snapshot. Large Event
content uses a bounded preview and exact content reference. Work that cannot
form a minimum Snapshot is refused before it becomes pending.

`CapabilityKey` is a digest of the public contract, replay policy, result-Event
obligation, and adapter-defined non-secret data that fixes external meaning,
such as a filesystem root, peer identity, or MCP server identity. App freezes
one registry for each owner run. Recovery executes a pending Operation only when
the new registry resolves its exact stored key; otherwise the Operation becomes
`Blocked`. Compatible credential rotation does not change the key.

Before Operation commit, the adapter validates the request and derives any
exclusive resource key. A capability that supplies no key promises that its
different Operations may overlap safely or serializes its resource internally.
The registry gives adapters a common namespace for known shared protocol
resources. Arbitrary process side effects remain governed by Decision
independence and adapter preconditions rather than kernel-wide transaction
isolation.

Every handler receives the stable Operation identity, Attempt mode, and
deadline. Local, process, MCP, peer, and agent implementations share this
contract. MCP is a transport. Skills provide instructions and bounded
resources, not authority or persistence.

Adding an adapter for an existing contract changes App registration and tests,
not Core, Runtime, or schema. A genuinely new semantic transition changes Core
deliberately.

A persistent peer is another store. Delivery derives one receiver Event from
the sending Operation. Exact retries find that Event; the stores otherwise
share no state.

## State and Persistence

Current state contains shared semantic views and per-thread context. Causal
history is projected from Events, Operations, and terminal Attempts. Updating a
current view never rewrites its cause. Source, authenticated principal,
assurance, payload digest, and model interpretation remain distinct facts.

The storage model has six application tables:

| table | durable fact |
|---|---|
| `state` | shared semantic state, value revisions, and global allocators |
| `threads` | per-thread context and revision |
| `events` | sourced reasons for model Decisions |
| `operations` | semantic intent and lifecycle |
| `attempts` | physical calls, reconciliation, and immutable completion |
| `content_objects` | content identity, metadata, and availability |

The singleton shared state, thread collection, causal chain, and deduplicated
content have different cardinalities and lifecycles. Memory, reminders, skills,
tools, peers, and subagents reuse these facts.

F# storage types are the schema authority. One description defines columns,
nullability, keys, checks, indexes, encoders, and decoders. It generates SQLite
DDL and commands and validates the opened catalog. Transactions assign one
global position to causal facts.

Large content lives under `store/content/` by digest. Publication synchronizes
and verifies bytes before a `ContentId` becomes durable. Current semantic state
and every unfinished Event, Operation, or Attempt protect all content reachable
through their references and exact dependencies. Explicit byte-budget
compaction applies only to unprotected content. It keeps identity, digest,
source, order, and outcome while changing only later content views. Automatic
housekeeping removes verified staging and unreferenced content. A verification
or deletion failure leaves any surviving candidate eligible for a later pass,
marks the pass incomplete, and emits a bounded diagnostic. At a storage limit,
admission reports capacity.

Generated profile, goal, and memory files are disposable SQLite views. Backup
captures a consistent database, content objects, and manifest. Restore validates
identity, catalog, database integrity, and content digests before publication.

## Authority

Tool declarations, inputs, outputs, files, process text, peer messages, and
model responses are untrusted. Adapters validate and bound them before Runtime.
Configuration grants filesystem, process, network, credential, peer, and child
tool authority. Model-invoked adapters keep the raw agent store outside their
effective authority. An adapter must close or otherwise bound physical work
that survives cancellation; Runtime's late-result fence protects store state,
not operating-system resources. Deployment isolation is defined in
[Process and Network Boundary](docs/sandbox.md).

An agent begins from recorded seed material. Later seed-file edits do not
mutate existing state; semantic changes use ordinary Decisions.
