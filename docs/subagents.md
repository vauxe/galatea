# Subagents and Peers

Galatea supports two kinds of collaboration:

- a scratch subagent is an isolated child thread in the same store;
- a persistent peer is another configured agent store.

Both reuse Events, Operations, Attempts, capability outcomes, and stable
identities. They do not introduce another scheduler or persistence model.

## Scratch Subagent

`tools.subagents` activates one child environment, working directory, and
maximum published-tool surface. The `subagent` tool accepts:

- `start` with a prompt, optional material, and a selected tool subset;
- `steer` with a stable handle and message;
- `cancel` with a stable handle.

The start Operation identity is the handle. It derives the child thread, initial
Event, and one terminal parent Event. Repeating a start call therefore finds or
resumes the same logical scratch context.

## Isolation

The child context contains:

- the configured environment as profile and instruction;
- the configured working directory;
- the explicit prompt and material;
- only the child thread's Events and history;
- reply and continuation permission;
- the selected subset of configured child tools.

The child receives empty goal and memory views and no shared-state change
permission. Core therefore rejects profile, goal, or memory mutation in a child
Decision. A selected tool still runs under that adapter's configured authority.

The subagent capability fingerprint includes the environment, working
directory, and each allowed tool's public contract and adapter fingerprint. A
pending child start cannot recover under a changed child environment or tool
meaning.

## Execution and Completion

Each child model call and capability call is an ordinary Operation on the child
thread. Child runners and the main scheduler can overlap external waits;
SQLite orders their short commits. `max_subagents` bounds simultaneously
running child runners, while the common work and content limits govern their
durable records.

A child Decision may continue, call selected tools, or return one text reply.
Its first terminal outcome admits one stable `CapabilityResult` Event on the
parent thread:

```json
{"status":"completed","handle":"<operation-id>","report":"text"}
```

Runner failure reports `failed`; explicit cancellation reports `cancelled`.
The terminal Event identity fences later model commits for that child. Already
committed child capability Operations still complete or reconcile under the
common lifecycle before terminal cleanup finishes.

Steering derives one child Event from the steering Operation. Cancellation uses
the same terminal Event identity as completion. These identities turn retry
into lookup or exact admission.

## Scratch Recovery

The start Operation stores its terminal Event as `subject_id`. Startup scans
subagent Operations whose terminal Event is still absent, reconstructs the
stable child thread and initial Event when needed, and queues the same handle
under `max_subagents`.

The subagent adapter is `Repeatable` because start, steer, cancel, and terminal
reporting all use deterministic identities. Recovery cannot create a second
child or terminal report for the same logical call. Retention protects the
required start Operation and ancestry while a child remains active or needs
terminal cleanup.

## Persistent Peer

`peers` maps a short alias to one created agent directory. Sender activation
resolves and fingerprints:

- the receiver store path and agent identity;
- the receiver default thread;
- the effective content limits;
- pending-Event-slot, active-Operation, and reminder limits.

One receiver identity may have one alias, and an agent cannot configure itself
as a peer. Before every delivery, Galatea rereads and verifies the same
behavior-relevant values. JSON formatting and unrelated configuration fields do
not change peer identity.

The `message` tool accepts one configured alias and bounded nonblank text. The
sending Operation identity derives the receiver Event identity. Its source
contains the authenticated sender agent identity and the
`configured-local-agent-store` assurance label.

## External Inbox

The receiver's restricted inbox transaction can:

1. open and validate the existing store;
2. verify the receiver Event identity and content;
3. deduplicate before capacity accounting;
4. admit one input Event and its model Operation;
5. advance the global position and commit.

It cannot change shared state, claim work, run tools, or access credentials.
SQLite serializes this transaction with the receiver owner loop.

An exact retry returns the existing receiver Event. Different content under the
same identity is refused. A capacity or identity failure commits nothing. A
storage failure whose commit cannot be observed becomes `Indeterminate`; retry
uses the same identity and either finds the committed Event or performs the one
missing admission.

[Tool Interface](tool-interface.md) defines the common capability contract.
[Process and Network Boundary](sandbox.md) defines authority.
