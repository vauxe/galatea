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
      continuation: AgentContent option }
```

Profile, goal, and memory updates are typed `StateChange` values. Replies,
reminders, tools, peers, and subagents are capability calls. A continuation
requests another turn without pretending that external I/O occurred.
`AgentContent` is bounded, validated text, media, and referenced content.
Applying a continuation creates its derived Event and model Operation in the
same transaction.

`DecisionBasis` is the trusted validation input. It holds the allowed
state-change kinds, capability contracts and fingerprints, limits, selected
value revisions, and expected target revisions. `ModelContext` renders its
model-visible parts with selected content. Core validates a returned Decision
against the basis. Runtime alone compares its revisions with durable state
inside the apply transaction.

One Decision commits as a unit. Its changes and call intents either all become
durable or none do. Calls in one Decision are independent. Their order defines
stable identities and presentation order. A dependent call waits for a result
Event and a later Decision.

## Failure Contract

Every handled failure has one owning boundary and remains visible as a returned
problem, a durable lifecycle or content state, or a bounded operational
diagnostic. The owning boundary preserves the known invocation outcome. It
acknowledges only committed work and replays an external effect with an
indeterminate outcome only when its stored `ReplayPolicy` permits it.

Before external I/O, an unproved precondition, authority, identity, capacity,
or durable claim closes that path without a partial commit. After external I/O
may have begun, an inconclusive outcome becomes `Indeterminate`. Failure to
retain or later read returned content changes its resolution, not the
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
thread, source, kind, and payload digest finds the existing fact; changing any
value is a conflict.

External ingress atomically stores the Event, its source and admission
accounting, and its derived model Operation before acknowledging success. A
failure before that commit stays retryable under the same identity.

Each Event identifies one model Operation derived from the Event identity. The
Event is an immutable input fact; the Operation owns the lifecycle of deciding
it. A model Attempt stores the exact `ModelContext` and `DecisionBasis`
associated with one provider call. A stale response adds another Attempt to the
same Operation.

Operations accepted from a Decision derive from its model Attempt and their
position in that Decision. A capability Operation stores its exact request and,
when it uses a shared stateful resource, one adapter-derived `ExclusionKey`.
Each Operation declares whether completion creates one result Event. Independent
later Events use child Operations, so capacity and recovery need no
feature-specific protocol.

The loop is:

```text
Ready model Operation
  -> load its Event and build ModelContext from DecisionBasis
  -> atomic claim: verify DecisionBasis, claim Operation, store running Attempt
  -> external call
  -> atomic completion: store terminal Attempt and apply the Decision
     or transition the Operation
  -> child Operations and result Events
```

One process holds the store's `SchedulerLock` for its whole scheduling and
recovery run. A restricted inbox may admit external Events, but it cannot claim
work or recover Attempts. Startup recovery begins only after acquiring the
`SchedulerLock`.

An Operation's stored logical state is open, completed, or blocked with a
problem; it also stores `ready_at`. Its ready, waiting, and running scheduling
views derive from that state, the current time, and its Attempts. Claiming
conditionally inserts a running Attempt in one SQLite transaction. A failed
compare-and-set means another worker owns the work.
Constraints allow one running Attempt per Operation, one running model Attempt
per thread, and one running Attempt per `ExclusionKey`. Runtime commits before
external I/O and holds no transaction while waiting. Independent threads and
calls may wait concurrently under worker bounds.

A returned model Decision has one `DecisionOutcome` stored beside its Attempt
outcome:

- `Applied` completes the Attempt and model Operation, applies state, and
  inserts ordered child Operations in one transaction;
- `Rejected` completes the Attempt with a bounded problem and retries the same
  model Operation at `ready_at`;
- `Stale` completes the Attempt and retries that Operation with a fresh
  `ModelContext` and `DecisionBasis`.

Status derives an Event's pending, blocked, or handled view from its model
Operation. Retry context includes the last relevant problem. Exhausting the
Attempt bound moves the Operation to `Blocked`, visible to status and explicit
operator action. A model `RetryAt` or `Indeterminate` requeues the Operation
while attempts remain because only an applied Decision can change agent state;
`Refused` or `Failed` blocks it.

Runtime races every handler against the Attempt deadline. A deadline completes
the Attempt with the boundary's known outcome or `Indeterminate` and releases
the worker; it does not claim that physical work stopped. A later handler return
commits only while that exact Attempt is still Running. Otherwise its
compare-and-set fails, the return cannot change state or trigger replay, and
Runtime emits a bounded diagnostic tied to that Attempt.

A deadline releases the worker, not an `ExclusionKey`, while physical work may
continue. An Operation whose latest Attempt is `Indeterminate` keeps that key
across recovery until the adapter or a reconciliation Attempt proves
termination, or until the adapter's guaranteed maximum lifetime expires.

## Outcomes and Content

Models and capabilities use the same outcome algebra:

```fsharp
[<RequireQualifiedAccess>]
type DecisionOutcome =
    | Applied
    | Rejected of Problem
    | Stale

[<RequireQualifiedAccess>]
type CallOutcome<'output> =
    | Returned of 'output
    | Refused of Problem
    | Failed of Problem
    | RetryAt of Instant * Problem
    | Indeterminate of Problem

[<RequireQualifiedAccess>]
type StoredOutput =
    | NoContent
    | Content of ContentDigest
    | NotStored of Problem
```

A model returns `CallOutcome<Decision>` and a capability handler returns
`CallOutcome<AgentContent option>`. A returned model call therefore always has
a Decision. Runtime maps returned content to `StoredOutput` and stores one
immutable `CallOutcome<StoredOutput>` on the Attempt. Reading
`StoredOutput.Content digest` resolves to `Result<AgentContent, Problem>`.

Outcome records what happened to the invocation. Content resolution records
whether its bytes can be read now. Compaction, corruption, or external deletion
may change resolution; they do not change the stored outcome or content digest.
Replay uses the outcome and replay policy.

`Refused` means the request was not accepted. `Failed` is conclusive.
`RetryAt` supplies the earliest retry instant. `Indeterminate` is reserved for
an external effect whose outcome the boundary cannot establish. Adapters
classify these outcomes at the boundary that knows their meaning. `Problem` is
one bounded structured diagnostic value; its surrounding outcome or lookup
supplies the meaning.

## Scheduling, Recovery, and Capacity

Ready Operations have a monotonic position and `ready_at`. Each worker kind
claims its oldest eligible work. Backoff updates `ready_at`; durable positions
provide fairness across restarts without sweep cursors.

```fsharp
[<RequireQualifiedAccess>]
type AttemptKind =
    | Execute
    | Reconcile

[<RequireQualifiedAccess>]
type ReplayPolicy =
    | Repeatable
    | AtMostOnce
```

Each Operation has a bounded Attempt count, and each execution or reconciliation
gets a new Attempt. A capability Operation stores its `ReplayPolicy`.
Interrupted repeatable work may retry after backoff. At-most-once work with an
indeterminate outcome waits for reconciliation or an operator decision.

For capability work, `Returned`, `Refused`, and `Failed` settle the Operation.
`RetryAt` requeues it at the supplied instant, and `Indeterminate` follows
replay policy. Completion, any required result Event, and that Event's model
Operation commit together.

The running Attempt is durable before the effect. If completion cannot be
stored, recovery still finds that running Attempt and records `Indeterminate`
after storage is available. Logical quotas cannot promise that a filesystem
will accept a future write.

Capacity accounting derives a fixed terminal allowance from every unfinished
Operation. The allowance covers its bounded terminal Attempt fields. When the
Operation declares a result Event, it also covers that Event, its derived model
Operation, and the model Operation's terminal allowance. Completion atomically
turns the obligation into those records. External ingress admits an Event and
its model Operation under the same limits, after stable-identity deduplication.

Returned content uses the available content-byte budget. If it does not fit,
completion stores `NotStored` with a capacity problem while preserving the
invocation outcome and replay decision. Reminders and scratch subagents express
future notifications as ordinary child Operations with a result-Event
obligation.

Decision admission checks revisions and capacity for all resulting records and
content in one transaction. An over-capacity Decision commits no partial state
or calls.

## Context and Capabilities

The profile, each goal, each memory item, and each thread context have their own
revision. The apply transaction rechecks the revisions named by the
`DecisionBasis`, then applies the validated changes to current stored values.
Changes committed after the basis was built remain intact when they are outside
that set.

A regular thread may use shared semantic state. A scratch thread uses its
configured instruction, explicit material, child history, and selected
capabilities. Its allowed shared-change set is empty, so Core rejects direct
parent-state mutation. The parent receives one terminal Event; status and
steering are explicit calls.

`ModelContext` always includes the triggering Event, thread, instruction, and
the allowed changes and capabilities rendered from `DecisionBasis`. Optional
goals, recent history, and memory fill the remaining byte budget in
deterministic order. Each truncated section has one omission descriptor with
its count and stable recall selector: identities or a range.

The bounded recall capability is part of the minimum context and uses the same
thread and state authority, so retained facts remain reachable without entering
every `ModelContext`.

Configuration activation, Event admission, and Decision admission each verify
that their required material fits a valid minimum `ModelContext`. Large Event
content uses a bounded preview and exact content reference. Work that cannot
form a minimum `ModelContext` is refused before it becomes pending.

`CapabilityFingerprint` is a digest of the public contract, `ReplayPolicy`,
whether completion must create a result Event, and adapter-defined non-secret
data that fixes external meaning, such as a filesystem root, peer identity, or
MCP server identity. App freezes one registry while it holds the `SchedulerLock`.
Recovery executes a pending Operation only when the new registry resolves its
exact stored fingerprint; otherwise the Operation becomes `Blocked`. Compatible
credential rotation does not change the fingerprint.

Before Operation commit, the adapter validates the request and derives any
`ExclusionKey`. A capability that supplies no key promises that its different
Operations may overlap safely or serializes its resource internally. The
registry gives adapters a common namespace for known shared protocol resources.
Arbitrary process side effects remain governed by Decision independence and
adapter preconditions rather than kernel-wide transaction isolation.

Every handler receives the stable Operation identity, `AttemptKind`, and
deadline. Local, process, MCP, peer, and agent implementations share this
contract. MCP is a transport. Skills provide instructions and bounded resources,
not authority or persistence.

Adding an adapter for an existing contract changes App registration and tests,
not Core, Runtime, or schema. A genuinely new semantic transition changes Core
deliberately.

A persistent peer is another store. Delivery derives one receiver Event from
the sending Operation. Exact retries find that Event; the stores otherwise
share no state.

## State and Persistence

Current state contains shared semantic state and per-thread context. Causal
history is projected from Events, Operations, and terminal Attempts. Updating a
current value never rewrites its cause. Source, authenticated principal,
assurance, payload digest, and model interpretation remain distinct facts.

The storage model has six application tables:

| table | durable fact |
|---|---|
| `state` | shared semantic state, value revisions, and global allocators |
| `threads` | per-thread context and revision |
| `events` | immutable sourced reasons for model Decisions |
| `operations` | semantic intent and lifecycle |
| `attempts` | physical calls, reconciliation, and immutable completion |
| `content_objects` | content digest, metadata, and availability |

The singleton shared state, thread collection, causal chain, and deduplicated
content have different cardinalities and lifecycles. Memory, reminders, skills,
tools, peers, and subagents reuse these facts.

F# storage types are the schema authority. One description defines columns,
nullability, keys, checks, indexes, encoders, and decoders. It generates SQLite
DDL and commands and validates the opened catalog. Transactions assign one
global position to causal facts.

Large content lives under `store/content/` by digest. Publication synchronizes
and verifies bytes before a durable record may reference its `ContentDigest`.
Current semantic state and every unfinished Operation protect all content
reachable through their Events, Attempts, references, and exact dependencies.
Explicit byte-budget compaction applies only to unprotected content. It keeps
digest, source, order, and outcome while changing only later content resolution.
Automatic housekeeping removes verified staging and unreferenced content. A
verification or deletion failure leaves any surviving candidate eligible for a
later pass, marks the pass incomplete, and emits a bounded diagnostic. At a
storage limit, admission reports capacity.

Backup captures a consistent database, content objects, and manifest. Restore
validates identity, catalog, database integrity, and content digests before
publication.

## Authority

Tool declarations, inputs, outputs, files, process text, peer messages, and
model responses are untrusted. Adapters validate and bound them before Runtime.
Configuration grants filesystem, process, network, credential, and peer
authority, and selects the tools available to child agents. Model-invoked
adapters keep the raw agent store outside their effective authority. An adapter
must close or otherwise bound physical work that survives cancellation.
Runtime's conditional Attempt completion protects store state, not
operating-system resources. Deployment isolation is defined in
[Process and Network Boundary](docs/sandbox.md).

An agent begins from recorded seed material. Later seed-file edits do not
mutate existing state; semantic changes use ordinary Decisions.
