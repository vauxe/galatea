# Architecture

Galatea is a persistent agent runtime for long, tool-assisted work. Its design
starts with one loop: an Event asks the model for a Decision; the Decision
changes state and creates capability work; completed capability work may create
another Event.

```text
Event -> model Operation -> Attempt -> Decision
                                  |-> StateChange
                                  |-> capability Operation -> Attempt -> result Event
                                  `-> continuation Event
```

The store preserves this loop across process restarts. Interfaces, providers,
tools, packages, and transports remain replaceable App adapters around it.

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
one lifecycle for all capabilities. App translates each external protocol once
at its boundary.

## Core Contract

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
replies, published tools, and reminders. A continuation requests another model
turn without representing external I/O. Calls in one Decision are independent;
a dependent step waits for a result Event and a later Decision.

The `DecisionBasis` freezes every fact needed to judge a response: permissions,
limits, selected state revisions, expected mutation revisions, capability
contracts and fingerprints, and model-visible instruction and resource
digests. Core validates a Decision against that basis. Runtime rechecks the
durable revisions and referenced content inside the commit transaction.

One Decision either commits all valid state changes, ordered capability
Operations, and an optional continuation, or commits none of them. Only an
applied Decision changes semantic state.

## Event, Operation, and Attempt

The durable causal model has three records:

| record | owns |
|---|---|
| Event | one sourced reason for a model Decision |
| Operation | one logical model or capability intent and its lifecycle |
| Attempt | one physical execution or reconciliation of an Operation |

An external source supplies a stable Event identity, thread, source identity,
kind, and payload. Admission stores the Event and its model Operation in one
transaction before acknowledging it. An exact retry finds the same Event. A
reused identity with different meaning is a conflict.

Each Event has one model Operation derived from its identity. The model
Operation owns pending, blocked, and handled progress for that Event. A model
Attempt stores the exact `ModelContext` and `DecisionBasis` sent to the
provider. Its terminal record stores provider evidence and, for a returned
response, the canonical Decision and `DecisionOutcome`.

Capability Operations derive from the parent model Attempt and their position
in its Decision. The stored payload is the exact `CapabilityCall`; its variant
defines reply, tool, schedule, or cancellation behavior. An Operation also
stores its adapter fingerprint, replay policy, optional shared-resource
`ExclusionKey`, and whether a successful result creates an Event.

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

## Persistence

Runtime uses six SQLite tables:

| table | fact |
|---|---|
| `state` | current shared state, revision, and global position allocator |
| `threads` | one current thread context and revision per thread |
| `events` | immutable sourced inputs and their retained payloads |
| `operations` | logical model and capability work |
| `attempts` | running and terminal physical tries |
| `content_objects` | digest-addressed retained bytes |

The F# row records in `TypedSchema.fs` are the schema source. Runtime reflects
their fields into strict SQLite columns, derives finite-union checks, adds the
declared keys and indexes, and validates the complete SQLite catalog when the
store opens. A catalog mismatch stops activation.

Separate records are required because their cardinalities and lifecycles
differ: one Event has one model Operation; a Decision may create many
capability Operations; one Operation may have many Attempts; the current state
may be revised without changing those immutable causal records. The six tables
are the normalized form of those facts, not feature-specific storage.

Payload columns are optional retained detail. Identity, ordering, lifecycle,
outcome, source, and digest metadata remain durable when eligible old detail is
retired.

## Ordered Execution

One process holds `agent.lock` for the complete scheduler and recovery run.
SQLite still accepts a restricted external-inbox transaction for peer ingress.
That transaction can admit one bounded Event; it cannot claim work or change
state.

An Operation is `Open`, `Settled`, or `Blocked` and carries `ready_at`. Ready,
waiting, and running are derived scheduling views. Claiming an Operation and
inserting its running Attempt are one conditional transaction. Constraints
allow one running Attempt per Operation, one running model Attempt per thread,
and one running Attempt per exclusion key.

The scheduler claims the oldest eligible work. Independent threads and
capability calls can wait concurrently under `max_concurrent_calls`. Backoff
changes `ready_at`, so a delayed retry does not block unrelated work.

For a returned model response, the Attempt records one `DecisionOutcome`:

- `Applied` commits the Decision and settles the model Operation;
- `Rejected` records the bounded validation problem and makes the same
  Operation eligible at its next `ready_at`;
- `Stale` rebuilds context for the same Operation from current revisions.

A conclusive provider refusal or failure blocks the Operation for explicit
inspection or operator action. Retryable outcomes retain the same logical
Operation and create a new Attempt. The scheduler does not impose a lifetime
Attempt count; each Attempt still has a deadline and consumes bounded active
capacity.

## Outcomes and Recovery

Models and capabilities share one invocation-outcome algebra:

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

For a capability that creates a result Event, `Refused` and `Failed` settle the
Operation and put the bounded problem in that Event. The model can then repair
its request without replaying the failed call. A capability without a result
Event and a model Operation block on these conclusive outcomes because no
causal feedback turn exists.

Invocation outcome and output availability are separate facts. Runtime records
returned content by digest. A result too large for available storage becomes
`NotStored`; a later missing or corrupt content object resolves as unavailable.
Neither condition rewrites the stored invocation outcome or licenses a replay.

Runtime races each adapter call against the Attempt deadline. A deadline
releases the worker but does not claim that physical work stopped. A late
adapter return commits only while that exact Attempt is still running; another
state produces a bounded diagnostic and no semantic change.

`ReplayPolicy.Repeatable` permits another execution after an interrupted
Attempt. `ReplayPolicy.AtMostOnce` requires reconciliation or explicit operator
resolution after an indeterminate outcome. An exclusion key remains held while
physical work may still own the shared resource.

Operator resolution adds a terminal `Reconcile` Attempt. It can reopen the same
Operation for retry, settle it as failed, or confirm a capability result. A
confirmed result Event and its model Operation commit with the resolution. A
model Operation can be retried or settled as failed; a returned model response
still requires a Decision.

Startup recovery has two phases. After activation preflight opens the store,
Runtime settles abandoned model Attempts without calling a provider. App then
activates the provider and capabilities and freezes their registry. Runtime
recovers pending capability Attempts by the exact stored fingerprint. A
registry mismatch blocks that Operation instead of running it under changed
meaning.

## Capacity and Retention

Admission reserves enough durable capacity to finish accepted work. An open
Operation carries a terminal allowance for its final Attempt fields. An
Operation that creates a result Event also reserves that Event, its model
Operation, and the model Operation's terminal allowance. Completion converts
the reservation into those records atomically.

Limits bound a single value, active work, one scheduler wave, and retained
history. They do not bound the number of turns in a goal or total elapsed work.
`serve` may continue scheduling as long as work remains and the host keeps it
running.

History payload retention is opt-in through `max_history_bytes`. A bounded pass
clears the oldest eligible Event and settled capability-Operation payloads
while preserving causal metadata. Current evidence, unsettled ancestry, active
subagents, and required model context remain protected. Unreferenced content
objects and recognized staging files are collected in bounded passes.

## Context and Recall

Profile, each goal, each memory, and each thread have explicit revisions. A
regular thread may use shared state. A scratch thread receives its configured
instruction, material, history, and selected capabilities; its shared-state
change permissions are empty.

Every `ModelContext` contains the runtime instruction, Decision format, thread,
profile, triggering Event, and exact allowed capabilities. Goals, recent
history, and memories fill the remaining byte budget deterministically. Each
omitted section carries a count and stable recall range or identities.

History is projected from Events, capability Operations, and terminal Attempts
instead of copied into another table. The always-published `recall` capability
pages history, current memories, and content metadata against a fixed snapshot.
Retired detail is represented as unavailable while its causal identity remains
searchable.

This supports long research: current goals carry the task, memories retain
selected findings and evidence, content objects hold large artifacts, recall
recovers older facts, continuations request another turn, and subagents can
explore independent branches. Per-call bounds protect resources without
declaring the task finished.

## Capability Registry

`CapabilityAdapter` is the Runtime boundary for agent-requested external work.
Each registration supplies:

- a public name, description, and JSON input schema;
- an adapter identity and behavior fingerprint;
- a replay policy and result-Event rule;
- request validation and an optional exclusion key;
- execution and optional reconciliation.

The fingerprint combines the public contract with non-secret values that fix
external meaning: for example a filesystem root, a peer identity, an MCP
transport identity, a Skill digest, or a Docker Sandbox binding. Credential
rotation that preserves meaning stays outside it.

`AgentActivation` validates one agent directory, resolves limits, validates
selected package manifests, and verifies the sandbox binding before the store
opens. After registry-independent model recovery, App activates Skills, MCP,
the provider, and built-in adapters. It freezes that registry for capability
recovery and execution.

The App layer has four extension directions:

| direction | contract | examples |
|---|---|---|
| environment to agent | sourced, bounded, deduplicated Event admission | console input, ASR, webhooks, file watchers, external schedules |
| agent to environment | `CapabilityAdapter` | tools, replies, TTS, notifications, devices, peers |
| client to and from agent | Event admission, bounded projections, and typed host actions | CLI, TUI, web, desktop, voice sessions |
| agent to model | `ModelAdapter` | hosted APIs and local model services |

These are responsibility directions, not mandatory process types. An adapter
may run in process or use MCP, HTTP, WebSocket, a subprocess, or a message
broker. SQLite remains the semantic authority. A broker can carry ingress,
commands, or projections, but delivery acknowledgements do not replace the
Event and Operation commit rules.

A UI submits input through Event admission and renders projections. Voice
input is an ingress adapter; speech and avatar actions are capabilities. A 2D
or 3D client can consume typed action results while the durable agent loop stays
independent of its rendering engine.

## Packages and Skills

`plugins` selects directories under `<agent>/plugins/`. Activation validates
each Agent Plugins 1.0 `plugin.json`, records its manifest digest, discovers the
fixed `skills/` component, and reports package or component problems. Galatea's
portable package surface is the specification's Skills client conformance. MCP
servers are configured through `tools.mcp`, where their authority and transport
are explicit.

`tools.skills` also activates direct packages under `<agent>/skills/`. Each
valid package follows the Agent Skills `SKILL.md` contract. Activation binds
its name, description, directory, and instruction digest. An instruction load
rechecks that digest. A resource load reads a confined path and returns the
digest observed by that call.

Skill instructions can shape reasoning and response style. They do not grant a
tool, credential, filesystem root, network destination, or process right.
Installing or selecting an extension is a typed host action governed by host
policy. A model may request that action; it cannot authorize itself. The next
activation validates and freezes the approved artifact before pending work can
use it.

## Docker Sandbox Boundary

The durable shell uses one pre-created Docker Sandbox with the `shell` agent.
Configuration names an absolute standalone `sbx` executable, sandbox name, and
workspace.
`tools.local.root` and the sandbox workspace are the same absolute path. The
agent directory and workspace do not overlap.

On WSL, the executable may be the Windows `sbx.exe`. The Windows CLI reports a
WSL workspace as `\\wsl.localhost\<distribution>\...`; activation maps that
form for the current WSL distribution to the configured Linux path before the
exact workspace comparison.

Before opening the store, activation runs `sbx version`, reads `sbx ls --json`,
and verifies the exact sandbox name, agent kind, and mounted workspace. It reads
`sbx policy ls <name> --json`, canonicalizes that policy, and includes its
digest with the CLI version and binding in the shell capability fingerprint.
Before planning each new shell command, it reads the policy again. A read
failure or changed digest refuses that command.

Each model-selected command runs as:

```text
sbx exec -i --workdir <cwd> <name> /bin/sh -c <command>
```

The configured local root and exclusions constrain the starting directory.
Docker Sandbox policy and its VM boundary own the command's filesystem,
process, and network authority. The host-side shell worker owns durable input,
output, session identity, and reconciliation. Terminating the local `sbx exec`
client is recorded as indeterminate until the sandboxed command's outcome can
be established. Docker remains the enforcement authority if host policy changes
after Galatea's pre-launch check.

Host providers, local file adapters, configured MCP transports, peers, and
package activation keep their own explicit App authority. New process-backed
capabilities must declare and fingerprint their execution boundary rather than
inherit shell authority implicitly.

## Subagents and Peers

A scratch subagent is a child thread in the same store. Its start Operation
derives a stable handle, child thread, initial Event, and one terminal parent
Event. It uses the same model and Attempt lifecycle with an explicitly selected
tool subset. Its context cannot mutate shared profile, goals, or memories.
Steering and cancellation derive stable Events, so retry is idempotent.

A persistent peer is another agent store selected by an App configuration
alias. The sender fingerprint binds the receiver agent and default thread plus
the effective limits that govern delivery. Each sending Operation derives one
receiver Event. Exact retry finds that Event; the stores share no semantic
state.

## Failure Visibility

Validation failure returns a bounded problem before the invalid transition.
Storage failure preserves the last committed state. External ambiguity becomes
`Indeterminate`. Missing retained content becomes unavailable at resolution.
Invalid schema, configuration, package, sandbox, fingerprint, or durable data
stops the owning activation or Operation.

Best-effort cleanup and rejected late returns use bounded operational
diagnostics tied to stable identities. They never substitute for a semantic
outcome. This keeps recovery fail-closed while avoiding feature-specific error
paths.
