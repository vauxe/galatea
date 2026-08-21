# Subagents and Peers

Galatea supports two forms of delegated work:

- a scratch subagent is a bounded child context inside one agent store;
- a persistent peer is another agent store reached through configured message
  admission.

Both use ordinary tool calls, operations, attempts, observations, and events.

## Scratch Context

`tools.subagents` configures one child environment, working directory, and
maximum tool surface. The `subagent` tool accepts:

- `start` with a prompt, optional material, selected tools, and smaller
  execution bounds;
- `steer` with a stable handle and one message;
- `cancel` with a stable handle.

The start operation identity is the handle. It derives one child thread, one
initial event, and one terminal event identity. Repeating start therefore
reopens the same logical scratch context.

## Context Isolation

The child model context contains:

- the configured child environment as its profile and instruction;
- the configured child working directory;
- the explicit prompt and material;
- the child thread's own events and history;
- reply and continuation capabilities;
- the subset of configured child tools selected by the start request.

The context uses empty goal and memory views. Main-thread profile, goals,
memories, history, and unselected tools stay outside the child projection. A
selected tool still runs under that tool adapter's configured host authority.

The child uses the activated model adapter. Every child model call and tool
call is an ordinary operation on the child thread. It receives the same hard
attempt deadlines, work capacity, durable observations, and restart recovery as
other operations.

## Execution and Completion

One scratch runner advances only its child thread. Runners and the main loop may
overlap model and adapter waits. SQLite serializes their durable mutations. A
child decision checks and advances only its thread revision. Parent shared
state changes remain main-thread decisions, which also check the shared-state
revision used by their context. A stale decision is refused and rebuilt from
current state.
The terminal event is checked again in the decision transaction. A model
response cannot commit new effects after completion, failure, or cancellation.

A child decision may continue, call a selected tool, or return one text reply.
A reply is the complete decision for its turn. Completion admits one stable
`OperationChange` event on the parent thread containing:

```json
{"status":"completed","handle":"<operation-id>","report":"text"}
```

Exhausted bounds, an idle context without a reply, or a runner failure admit one
stable `failed` terminal event with a report. Cancellation admits one stable
`cancelled` terminal event and signals the current wait to stop. The runner
then closes child model work and processes tool effects committed by earlier
turns. An interrupted at-most-once effect remains `Uncertain`; it is not
reported as returned or replayed.

The start operation records the terminal event identity as its subject. This
single relation lets startup find every scratch context whose terminal event
has not yet been admitted, including a start operation that already returned
its handle.

## Bounds

The host enforces:

- `max_subagents` concurrently running scratch runners;
- `max_threads` across main and child threads;
- up to 16 child model turns;
- up to 4 effects in one child turn;
- a total child duration no greater than `model_attempt_ms`;
- common context, history, content, pending-work, and active-operation limits.

A start request may choose smaller turn, action, and duration bounds. Child
tools come from the configured allowlist, and each start selects a subset.

## Scratch Recovery

The `subagent` handler is `Repeatable` because all control operations derive
stable child events or terminal events from their operation identities.

On startup, Runtime first recovers stored model and effect attempts. After the
model and tool registry are active, the subagent host scans start operations
whose subject terminal event is still absent. It recreates a missing child
thread or initial event idempotently and schedules one runner for the same
handle. It also resumes terminal children that still have committed effects to
finish. Recovery queues these sessions behind the same `max_subagents` running
limit. Retention keeps each required start operation until this cleanup no
longer needs its selected tools and bounds. An admitted terminal event prevents
another report and fences new model decisions.

Steer messages also derive one child event per steer operation. Cancel derives
the same terminal event used by completion. These identities make replay a
lookup or exact admission rather than duplicate work.

## Persistent Peers

`peers` maps a short alias to one created agent directory. Sender activation
binds each alias to:

- receiver agent identity;
- receiver default thread;
- receiver configuration digest;
- receiver content and pending-work limits.

Duplicate receivers and a sender aliasing itself are rejected. Before each
delivery, the sender verifies the bound identity, default thread, and
configuration digest again.

The `message` tool accepts one configured alias and bounded nonblank text. Its
sending operation identity derives the receiver event identity. The receiver
event source authenticates the sender agent identity and assurance label.

## External Inbox Transaction

`agent.lock` selects one process as the receiver's owner loop. Peer delivery
uses a separate restricted inbox transaction that can only validate and admit
one ready input event while advancing the global position. SQLite serializes
that transaction with owner-loop commits.

The inbox transaction performs stable-identity deduplication before checking the
receiver's pending-event capacity. An exact retry returns the existing event.
Different content under the same event identity is refused. A new event at
capacity is refused without changing the receiver.

This narrow ingress allows delivery while the receiver owner is running. State,
goals, memories, operations, attempts, observations, tools, credentials, and
thread configuration remain under the receiver's own runtime and configuration.

## Peer Recovery

Peer delivery is `Repeatable` because the receiver event identity is stable.
A definite validation, identity, configuration, content, or capacity failure is
`Refused`. A storage failure whose commit outcome cannot be observed is
`Unknown`. Runtime recovery submits the same event identity, so it either finds
the committed receiver event or performs the single missing admission.

[Tool Interface](tool-interface.md) defines the common lifecycle.
[Process and Network Boundary](sandbox.md) defines directory and host authority.
