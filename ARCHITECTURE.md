# Architecture

This document explains the durable facts Galatea stores, how one Event becomes
model and capability work, and why Core, Runtime, and App are separate.

Use [README.md](README.md) to run Galatea. Use the subsystem documents for
configuration fields, limits, and adapter-specific behavior.

## System context

At the system boundary, Galatea is one system with three groups of external
relationships:

```mermaid
flowchart LR
    clients["Clients and input sources"]
    galatea["Galatea"]
    providers["Model providers"]
    capabilities["Files, Docker Sandbox, and MCP servers"]

    clients -->|"Events and control"| galatea
    galatea -->|"Replies and status"| clients
    galatea -->|"ModelContext"| providers
    providers -->|"Provider response"| galatea
    galatea -->|"Recorded requests"| capabilities
    capabilities -->|"Observed results"| galatea
```

Clients submit sourced Events. Galatea sends selected context to a model
provider and receives a proposed response. It invokes external capabilities
only through configured adapters. Galatea owns its durable state and storage;
the internal App, Runtime, and Core split is described under
[Layer responsibilities](#layer-responsibilities), and the stored records are
described under [Persistence and scheduling](#persistence-and-scheduling).

## Core concepts

| term | meaning |
|---|---|
| Event | a stored fact that gives the model a reason to make a Decision |
| Decision | the model's structured proposal: state changes, capability calls, and an optional continuation |
| Operation | the durable record of one logical request to a model or capability |
| Attempt | the durable record of one execution or result reconciliation for an Operation |
| capability | a kind of action the model may request through Runtime; each concrete request is a `CapabilityCall` |
| `position` | a global increasing sequence number assigned when an ordered durable record is committed |

Retrying the same logical request creates another Attempt, not another
Operation. A returned Decision is evidence on a model Attempt; it does not
change state until Core validates it and Runtime commits it.

## From input to result

An external input follows up to four phases. Derived Events return directly to
model work:

```text
record input Event -> obtain Decision -> commit Decision
                         ^                   |        |
                         |                   |        `-> run capabilities
                         |                   |                     |
                         +-- continuation Event <-----'             |
                         `------------- result Event <--------------'
```

1. **Record the input.** An input adapter supplies a bounded Event with a stable
   identity. Admission validates it and commits the Event with its model
   Operation before acknowledging the input.
2. **Ask the model.** Runtime builds `ModelContext` and `DecisionBasis` from one
   state snapshot. A claim transaction stores both values with a running model
   Attempt. Runtime then calls the provider outside the transaction.
3. **Commit the Decision.** App decodes a bounded Decision, Core validates it,
   and Runtime rechecks the recorded revisions and content references. One
   transaction commits all accepted state changes, capability Operations, and
   the optional continuation Event, or none of them. A continuation Event
   returns directly to model work.
4. **Run capabilities and feed results back.** Each capability Operation records
   a running Attempt before external I/O. A terminal result may create another
   Event, which returns to model work.

## Layer responsibilities

| layer | owns |
|---|---|
| `Galatea.Core` | bounded semantic types, context construction, Decision validation, and pure state transitions |
| `Galatea.Runtime` | persistence, durable order, admission, scheduling, Attempts, recovery, capacity, history, retention, and backup |
| `Galatea.App` | configuration, credentials, providers, tools, packages, processes, networks, and clients |

Dependencies point inward:

```text
Galatea.App -> Galatea.Runtime -> Galatea.Core
Galatea.App ------------------> Galatea.Core
```

This split keeps meaning independent of transport:

- Core has no database, provider, process, or network dependency.
- Runtime uses one lifecycle for model calls and capability calls.
- App converts each external protocol at one boundary.
- Reading or transporting a value does not transfer authority to define or
  commit it.

## Why Event, Operation, and Attempt are separate

The records have different identities and lifecycles:

- An Event is a durable reason to ask the model for a Decision. Its identity,
  thread, source, kind, content digest, and causal role do not change;
  retention may remove its stored payload.
- One Event owns one model Operation.
- One Decision may create several capability Operations.
- One Operation may have several Attempts.
- Current state may change without changing the causal records that led to it.

An exact external retry finds the existing Event. Reusing an Event identity
with different content, source, kind, or thread is a conflict. Capability
Operation identities derive from the parent model Attempt and the call's
position in its Decision.

This separation preserves three facts that a single task row would conflate:
what was requested, how many times it was tried, and what each try proved.

## Persistence and scheduling

Runtime stores six kinds of records:

| table | stored fact |
|---|---|
| `state` | current shared state, revisions, and the global position allocator |
| `threads` | current context and revision for each thread |
| `events` | sourced facts with stable identities and optionally retained payloads |
| `operations` | logical model and capability requests |
| `attempts` | running and terminal executions or result checks |
| `content_objects` | metadata for digest-addressed files |

The F# row types generate the strict SQLite schema. Runtime validates the whole
schema when it opens a store and does not migrate an incompatible schema.

Every Operation is in one state:

| state | meaning |
|---|---|
| `Open` | the Operation may run when it becomes eligible |
| `Settled` | its lifecycle is complete |
| `Blocked` | Runtime cannot continue safely without explicit resolution |

`ready_at` is the earliest time an Open Operation may be selected; it is not a
submission order. Among Operations that also satisfy the constraints below,
the scheduler chooses the earliest `ready_at`; equal times use the lowest
`position`.

Claiming an Operation and inserting its running Attempt are one transaction.
Operations that share an exclusion key run in `position` order. A later
Operation cannot become eligible until every earlier Operation with that key is
`Settled`, so a `Blocked` predecessor also blocks the queue. Claims allow at
most one running Attempt per Operation, one running model Attempt per thread,
and one running Attempt per exclusion key. Independent calls may overlap under
`max_concurrent_calls`.

Capacity is derived from Operations that are not `Settled`. Blocked work keeps
its capacity until it is resolved. This avoids a second set of mutable counters
that could drift from the durable records.

## Decision validation

A provider call runs outside a database transaction. Relevant state can change
while Runtime waits. Runtime therefore creates two values from the same
snapshot:

| value | purpose |
|---|---|
| `ModelContext` | the instructions and selected facts sent to the model provider |
| `DecisionBasis` | the permissions, limits, revisions, and digests used to validate the returned Decision |

The provider receives `ModelContext`, not `DecisionBasis`. Runtime stores both
on the model Attempt.

Validation has two stages:

1. Core rejects unpermitted calls and changes to existing state that was not
   selected into `ModelContext`.
2. Runtime checks the recorded revisions and every content reference in the
   commit transaction.

A changed selected revision makes the Decision stale. A change to unrelated
state does not, because that state did not inform the model and the Decision
cannot modify it. One valid Decision commits all of its changes and child work
atomically.

See [State, history, and context](docs/memory.md) for context selection and
revision rules. See [Provider boundary](docs/providers.md) for request and
response projection.

## Outcomes and recovery

Recovery follows evidence, not an assumption that an interrupted call failed.
The exact adapter outcomes and replay rules are owned by
[Tool interface](docs/tool-interface.md#adapter-contract). Architecturally,
three distinctions matter:

- a conclusive result can settle an Operation;
- permission to repeat a call is separate from knowledge of its result;
- reconciliation checks the original external action instead of performing a
  new one.

When no adapter can prove an at-most-once result, the Operation becomes
`Blocked`. A host may resolve it only after establishing new evidence; see
[Operator resolution](docs/tool-interface.md#operator-resolution).

An Attempt deadline ends Runtime's wait. It does not prove that physical work
stopped. A late result commits only while its exact Attempt is still running.

At startup, Runtime first records abandoned model Attempts without calling a
provider. App then activates one immutable capability registry. Only after that
can Runtime recover capability Attempts under the exact adapter contract that
authorized them. This ordering prevents recovery from inventing a model result
or running old work under new meaning. The exact startup sequence is owned by
[Process and network boundary](docs/sandbox.md#agent-activation).

See [Durable shell](docs/shell.md) for a reconciliation-capable adapter.

## State, history, and context

Galatea separates current values from the records that explain them:

- Current state contains the profile, current goals, current memories, and
  thread state.
- Events, Operations, and Attempts form durable history.
- Model history is a bounded projection of those records, not another source of
  truth.
- `recall` searches facts omitted from the active model context.
- Optional retention removes eligible old content while preserving stable
  identities, positions, lifecycle, outcomes, and digests.

Regular threads share profile, goals, and memories. A scratch subagent receives
an isolated child context and cannot change shared state.

Limits bound individual values, the number of incomplete Operations, one
scheduler wave, model context, and retained history. They do not impose a
lifetime turn or time quota on an agent or goal.

## Extension boundaries

New behavior enters through one of four existing directions:

| direction | contract | examples |
|---|---|---|
| environment to agent | sourced, bounded, deduplicated Event admission | console input, speech recognition, webhooks |
| agent to environment | `CapabilityAdapter` | tools, replies, speech output, notifications |
| client to and from agent | Event admission and bounded projections | CLI; possible terminal, web, desktop, or voice clients |
| agent to model | `ModelAdapter` | hosted APIs and local model services |

During activation, App builds one registry of capabilities and published tools.
It does not change that registry while the store is open. A stored adapter
contract binds each incomplete capability Operation to the meaning that
authorized it.

Selected Skills and Agent Plugins contribute bounded instructions and
resources. They do not grant tool, credential, filesystem, network, or process
authority. Scratch subagents reuse an explicit tool subset.

Galatea defines no Agent-to-Agent protocol. A system that coordinates
independent agents is an external integration: inbound work enters through
Event admission, and outbound work through a `CapabilityAdapter`. Its protocol
and lifecycle belong to the App boundary, not Core or another agent's store. A
future executable Agent Plugin may supply such adapters without changing these
boundaries.

SQLite remains the durable authority regardless of whether an adapter runs in
process or communicates through MCP, HTTP, WebSocket, a subprocess, or a
message broker.

## Invariants

The following rules must remain true:

1. External I/O starts only after the Operation and running Attempt are durable.
2. One logical request has one Operation; retries and result checks add
   Attempts.
3. One Decision commits all accepted changes and child work, or none.
4. A provider can propose a Decision but cannot write state or start a tool
   directly.
5. Recovery never runs an incomplete capability Operation under a changed
   adapter contract.
6. An unprovable external result remains `Indeterminate`; Runtime does not
   convert uncertainty into success or safe retry.
7. SQLite records are the source of truth; history and generated files are
   projections.
8. Resource bounds limit host exposure without becoming a lifetime task quota.
9. Invalid configuration, schema, durable data, or adapter identity stops the
   owning activation or Operation instead of guessing.

## Related documents

| subject | document |
|---|---|
| configuration, limits, store, backup | [Layout and configuration](docs/layout-and-config.md) |
| state, context, recall, retention | [State, history, and context](docs/memory.md) |
| provider request and Decision decoding | [Provider boundary](docs/providers.md) |
| capability adapters, built-in tools, MCP client | [Tool interface](docs/tool-interface.md) |
| process and network authority | [Process and network boundary](docs/sandbox.md) |
| shell sessions and reconciliation | [Durable shell](docs/shell.md) |
| scratch subagents | [Subagents](docs/subagents.md) |
