# Subagents

Galatea's scratch subagent is an isolated child thread in the same process and
store. It uses the same Event, Operation, Attempt, outcome, scheduling, and
persistence contracts as ordinary work. Galatea defines no separate
persistence format or scheduling rules for it.

## Scratch subagent

`tools.subagents` activates one child environment, working directory, and
maximum set of available tools. The `subagent` tool accepts:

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

## Execution and completion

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
The terminal Event identity prevents later model Decisions for that child from
committing. Already committed child capability Operations still complete or
reconcile under the common lifecycle before terminal cleanup finishes.

Each `steer` call derives one child Event from its Operation. Cancellation uses
the same terminal Event identity as completion. On retry, these identities find
the existing record or admit it exactly once.

Committing the terminal Event signals the parent host. The host waits on that
signal or the next due Operation instead of polling SQLite.

## Scratch recovery

The start Operation stores its terminal Event as `subject_id`. Startup scans
subagent Operations whose terminal Event is still absent, reconstructs the
stable child thread and initial Event when needed, and queues the same handle
under `max_subagents`.

The subagent adapter is `Repeatable` because start, steer, cancel, and terminal
reporting all use deterministic identities. Recovery cannot create a second
child or terminal report for the same logical call. Retention protects the
required start Operation and ancestry while a child remains active or needs
terminal cleanup.

## Related documents

| subject | document |
|---|---|
| subagent configuration | [Layout and configuration](layout-and-config.md) |
| common capability contract | [Tool interface](tool-interface.md) |
| process and store authority | [Process and network boundary](sandbox.md) |
