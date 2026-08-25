# Architecture

Galatea is a persistent agent runtime for long, tool-assisted work. It keeps
semantic state and causal history across model calls and host restarts while
leaving providers, tools, clients, and transports replaceable.

## Start with the Loop

Four terms describe the loop:

| term | meaning |
|---|---|
| Event | an immutable reason to ask the model for a Decision |
| Decision | the model's proposed state changes, capability calls, and optional continuation |
| Operation | one durable logical intent to call a model or capability |
| Attempt | one physical execution or reconciliation of an Operation |

Events, Operations, and Attempts are durable causal records. A returned
Decision is evidence on a model Attempt; only an applied Decision changes
semantic state or creates more work.

```text
Event -> model Operation -> Attempt -> Decision
                                  |-> StateChange
                                  |-> capability Operation -> Attempt -> optional result Event
                                  `-> optional continuation Event
```

One turn follows this order:

1. A source submits an Event with a stable identity. Admission commits that
   Event and its model Operation before acknowledging it.
2. The scheduler selects eligible work by `ready_at`, then by durable position,
   the global commit order.
3. For model work, Runtime builds the model input (`ModelContext`) and its
   validation snapshot (`DecisionBasis`), then records both on a running
   Attempt before calling the provider.
4. The provider runs outside a SQLite transaction. App decodes its response
   into one bounded `Decision` plus provider evidence.
5. Core validates the Decision against the basis. Runtime rechecks durable
   revisions and content references in the commit transaction.
6. The transaction either commits all state changes, capability Operations,
   and an optional continuation Event, or commits none of them.
7. Each capability Operation records a running Attempt before external I/O. A
   terminal result may create a new Event.
8. Every derived Event re-enters the same loop.

This is the complete semantic cycle. Features extend it through Event sources,
capability adapters, model adapters, or clients rather than new persistence
lifecycles.

## Layer Ownership

| layer | responsibility |
|---|---|
| `Galatea.Core` | validated semantic types, context construction, Decision validation, and pure state transitions |
| `Galatea.Runtime` | SQLite persistence, ordering, claims, Attempts, scheduling, recovery, capacity, history, retention, and backup |
| `Galatea.App` | agent activation, providers, tools, packages, credentials, process and network adapters, and user interfaces |

Dependencies point inward:

```text
Galatea.App -> Galatea.Runtime -> Galatea.Core
Galatea.App ------------------> Galatea.Core
```

Core has no database, provider, process, or transport dependency. Runtime uses
one lifecycle for every model and capability call. App translates each
external protocol once at its boundary.

## Design Rules

- Core owns meaning. Runtime owns durable order. App owns external authority.
- A model proposes a Decision. Core validates it and Runtime commits it.
- External work starts only after its Operation and running Attempt are durable.
- One logical intent is one Operation. Every physical try is an Attempt.
- Events are immutable facts. Progress is derived from their model Operations.
- One Decision commits all of its state changes and child work atomically.
- Bounded resource use protects the host without imposing a lifetime work
  quota on an agent or goal.
- A table or facade exists only when it owns an independent identity,
  cardinality, lifecycle, or authority rule.
- Errors close the transition they invalidate and remain visible at their
  owning boundary.

## Decision Contract

Content keeps text and referenced bytes explicit:

```fsharp
[<RequireQualifiedAccess>]
type ContentPart =
    | Text of ExactText
    | Media of ExactContentRef
    | Reference of ExactContentRef

type AgentContent = private AgentContent of ContentPart list
```

`ExactText`, `ExactContentRef`, and `AgentContent` are created through bounded
validation. A reference carries its digest, media type, byte length, and an
optional bounded preview.

A model returns one Decision:

```fsharp
type Decision =
    private
        { changes: StateChange list
          calls: CapabilityCall list
          continuation: AgentContent option }
```

State changes update the profile, goals, or memories. Capability calls cover
replies, published tools, and reminders. Calls in one Decision are independent;
a dependent step waits for a result Event and a later Decision.

`continuation = Some content` asks for another private model turn. The content
uses `AgentContent` because Runtime commits it as the payload of a typed,
bounded `EventKind.Continuation`. It is neither a user reply nor external I/O.
`None` ends this causal branch unless another call later creates an Event.

### ModelContext and DecisionBasis

Runtime builds these values together, but they serve different readers:

| value | reader | purpose |
|---|---|---|
| `ModelContext` | model adapter | semantic input for the next Decision |
| `DecisionBasis` | Core and Runtime | immutable facts used to validate a Decision against that input |

A revision is the increasing version of one mutable state value or thread.

`ModelContext` contains the instruction, Decision format, thread, profile,
selected goals, history, memories, omission counts, triggering Event, and
permissions. The provider bridge adds the exact tool publications allowed for
that call.

`DecisionBasis` contains those permissions and limits, the thread revision,
the revisions of the profile and selected goals and memories, capability
fingerprints, the instruction digest, and a resource digest derived from the
Decision format and capability fingerprints. It is stored with the model
Attempt; the provider receives `ModelContext`.

Core rejects unpermitted calls and mutations of state that was not selected
into the context. Runtime rejects a stale Decision when any recorded revision
has changed. A change to unrelated, unselected state does not make the Decision
stale.

One Decision either commits all valid state changes, ordered capability
Operations, and an optional continuation, or commits none of them.

## Event, Operation, and Attempt

The three causal records own different identities and lifecycles:

| record | owns |
|---|---|
| Event | one sourced reason for a model Decision |
| Operation | one logical model or capability intent and its lifecycle |
| Attempt | one physical execution or reconciliation of an Operation |

An external source supplies an Event identity, thread, source identity, kind,
and payload. An exact retry finds the same Event. Reusing the identity with
different meaning is a conflict.

Each Event has one model Operation derived from its identity. The model
Operation owns pending, blocked, and handled progress for that Event. Each
model Attempt stores the `ModelContext` passed to the provider and the
`DecisionBasis` built beside it. Its terminal record stores provider evidence
and, for a returned response, the canonical Decision and `DecisionOutcome`.

Capability Operations derive from the parent model Attempt and their position
in its Decision. The stored payload is the exact `CapabilityCall`. The
Operation also stores its adapter fingerprint, replay policy, optional
shared-resource `ExclusionKey`, and result-Event rule.

Every execution receives a stable context:

```fsharp
[<RequireQualifiedAccess>]
type AttemptKind =
    | Execute
    | Reconcile

type AttemptContext =
    { operationId: OperationId
      attemptId: AttemptId
      kind: AttemptKind
      deadline: Instant }
```

The Attempt is durable before external I/O begins. Runtime holds no SQLite
transaction while waiting for a model, process, peer, or network call.

## Persistence and Scheduling

Runtime uses six SQLite tables:

| table | fact |
|---|---|
| `state` | current shared state, revision, and global position allocator |
| `threads` | current context and revision for each thread |
| `events` | immutable sourced inputs and their retained payloads |
| `operations` | logical model and capability work |
| `attempts` | running and terminal physical tries |
| `content_objects` | catalog metadata for digest-addressed files under `store/content/` |

The F# row records in `TypedSchema.fs` are the schema source. Runtime reflects
their fields into strict SQLite columns, derives finite-union checks, adds the
declared keys and indexes, and validates the complete catalog when the store
opens. A mismatch stops activation.

Separate records are required because their cardinalities and lifecycles
differ: one Event has one model Operation; a Decision may create many
capability Operations; one Operation may have many Attempts; current state may
change without changing immutable causal records. The tables are the normalized
form of those facts, not feature-specific storage.

Event and capability-Operation payload columns are optional retained detail.
Identity, ordering, lifecycle, outcome, source, and digest metadata remain
durable after eligible old detail is retired.

One process holds `agent.lock` for a scheduler and recovery run. A restricted
external-inbox transaction may admit one bounded peer Event; it cannot claim
work or change state.

An Operation is `Open`, `Settled`, or `Blocked` and carries `ready_at`. The
scheduler selects the smallest eligible `ready_at`, then the lowest durable
position. Claiming an Operation and inserting its running Attempt are one
conditional transaction. Constraints allow one running Attempt per Operation,
one running model Attempt per thread, and one running Attempt per exclusion
key. Independent waits may overlap under `max_concurrent_calls`.

Admission and status derive one `AgentWorkUsage` from unsettled Operations.
Pending Event slots count unsettled model Operations and unsettled capability
Operations that reserve result Events. Active Operations count unsettled
capability Operations. Reminder capacity counts unsettled Operations whose
`reservesReminderSlot` fact is true. `subject_id` carries a correlated reminder
or subagent identity. Blocked work keeps its slots until it settles.

## Outcomes and Recovery

Three result types answer separate questions:

| type | question |
|---|---|
| `CallOutcome<'output>` | what can the adapter prove about this invocation? |
| `DecisionOutcome` | was a returned model Decision applied, rejected, or stale? |
| `RecordedOutput` | is returned content retained and available by digest? |

Models and capabilities share the invocation outcome:

```fsharp
[<RequireQualifiedAccess>]
type CallOutcome<'output> =
    | Returned of 'output
    | Refused of Problem
    | Failed of Problem
    | RetryAt of Instant * Problem
    | Indeterminate of Problem

[<RequireQualifiedAccess>]
type RecordedOutput =
    | NoContent
    | Content of ContentDigest
    | NotStored of ContentDigest * Problem
```

`Returned` records accepted completion. `Refused` means execution did not
start. `Failed` is a conclusive failed execution. `RetryAt` names the earliest
safe retry. `Indeterminate` means external work may have started but the
adapter cannot prove its outcome. The adapter classifies the result at the
boundary that owns the protocol.

For a returned model response, `DecisionOutcome.Applied` settles the model
Operation and commits the Decision. `Rejected` records a bounded semantic
problem. `Stale` records that a basis revision changed. Rejected and stale
responses keep the same model Operation and schedule a fresh Attempt.

For a capability with a result Event, conclusive `Refused` and `Failed`
outcomes settle the Operation and place the problem in that Event. The model
can repair its request without replaying the failed call. A capability without
a result Event, and a model Operation, block on these outcomes because no
causal feedback turn exists.

Invocation outcome and output availability remain separate. Runtime records
returned content by digest. A result too large for available storage becomes
`NotStored`; missing or corrupt retained content resolves as unavailable.
Neither fact changes the invocation outcome or permits a replay.

Runtime races each adapter call against the Attempt deadline. A deadline
releases the worker without claiming that physical work stopped. A late return
commits only while its exact Attempt is still running.

`ReplayPolicy.Repeatable` permits another execution after interruption.
`ReplayPolicy.AtMostOnce` requires reconciliation or explicit resolution after
an indeterminate outcome. An exclusion key remains held while physical work
may still own the shared resource.

Runtime exposes blocked-work resolution through `AgentOperation.resolve`.
Administrative resolution is an embedding API: a host reads blocked Operation
identities through `AgentInspection.read`, then supplies the identity, source
label, and a typed retry, returned, or failed resolution. Resolution adds a
terminal `Reconcile` Attempt. When a settled capability requires a result
Event, that Event commits with the resolution. The bundled CLI provides the
`create`, `open`, and `serve` operating flows. `Returned` confirms capability
work; a model Operation accepts retry or failed resolution, and applying a
model response still requires a Decision.

Startup recovery first settles abandoned model Attempts without calling a
provider. App then activates the provider and capabilities and freezes their
registry. Runtime recovers capability work by its stored fingerprint. A
registry mismatch blocks the Operation instead of running it under changed
meaning.

## State, History, and Context

Profile, goals, memories, and threads have explicit revisions. Regular threads
share profile, goals, and memories. A scratch thread receives its configured
instruction, material, history, and capability subset without shared-state
change permission.

Runtime builds a deterministic, bounded context from the triggering Event,
current state, and causal records. History is a projection of durable facts,
not another stored authority. Recall retrieves facts omitted from the active
context. Retention may remove old payloads but preserves their causal identity.

Admission reserves enough durable capacity to finish accepted work. Limits
bound one value, active work, one scheduler wave, model context, and retained
history. They do not bound total turns or elapsed work. Optional retention
clears eligible old payloads while preserving causal metadata and protected
ancestry, then collects unreferenced content in bounded passes.

This supports long research: goals carry the task, memories retain selected
findings and evidence, content objects hold large artifacts, recall retrieves
older facts, continuations request another turn, and scratch subagents can
explore independent branches.

[State, History, and Context](docs/memory.md) owns the exact state, context,
recall, retention, content, and generated-view contracts.

## Extension and Authority Boundaries

App freezes one registry of semantic capabilities and published tools. A
stored fingerprint binds each pending Operation to the meaning that authorized
it. Recovery proceeds only when the frozen registry resolves that meaning.
[Tool Interface](docs/tool-interface.md) owns publication, validation,
fingerprinting, built-in tool, Skill, and MCP details.

The App layer exposes four extension directions:

| direction | contract | examples |
|---|---|---|
| environment to agent | sourced, bounded, deduplicated Event admission | console input, ASR, webhooks, file watchers, schedules |
| agent to environment | `CapabilityAdapter` | replies, tools, TTS, notifications, devices, peers |
| client to and from agent | Event admission plus bounded projections | CLI; possible TUI, web, desktop, and voice clients |
| agent to model | `ModelAdapter` | hosted APIs and local model services |

These are responsibility directions, not required process types. Adapters may
run in process or communicate through MCP, HTTP, WebSocket, a subprocess, or a
message broker. SQLite remains the semantic authority; transport delivery does
not replace Event admission or Operation completion.

A UI submits Events and renders projections. Voice input is an Event source;
speech and avatar actions are capabilities. The durable loop stays independent
of any 2D, 3D, speech, or client framework.

Selected Agent Plugins and direct Skill packages contribute bounded
instructions and resources. Skill text may shape model reasoning and response
style, while configured adapters retain all tool, credential, filesystem,
network, and process authority. The deployment selects packages and
configuration before activation; activation validates and fingerprints the
selected artifacts. [Layout and Configuration](docs/layout-and-config.md)
owns package selection and activation details.

The shell capability runs model-selected commands through one verified Docker
Sandbox. Docker owns the command filesystem, process, and network boundary;
Galatea owns durable intent, session control, output, and uncertainty. Other
providers, local file tools, MCP transports, peers, and packages retain their
explicit App authority. See [Durable Shell](docs/shell.md) and
[Process and Network Boundary](docs/sandbox.md).

A scratch subagent is a child thread in the same store with an explicit
context and capability subset. A persistent peer is another configured store
reached through deduplicated Event admission. Both reuse the common causal
model. [Subagents and Peers](docs/subagents.md) owns their exact contracts.

## Failure Visibility

Validation failure returns a bounded problem before the invalid transition.
Storage failure preserves the last committed state. External ambiguity becomes
`Indeterminate`. Missing retained content becomes unavailable at resolution.
Invalid schema, configuration, package, sandbox, fingerprint, or durable data
stops the owning activation or Operation.

Best-effort cleanup and rejected late returns use bounded operational
diagnostics tied to stable identities. They never substitute for a semantic
outcome. Recovery remains fail-closed without feature-specific error paths.
