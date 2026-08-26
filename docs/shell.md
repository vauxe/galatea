# Durable shell

The `shell` capability—a model-requested external action—runs a command through
one verified Docker Sandbox. It keeps the command identity, pipe state, and
captured output on disk so an ordinary host-loop restart can resume the same
session.

## Activation

Production requires Linux or Android with `/usr/bin/setsid` and a verified
Docker Sandbox binding whose workspace is the local file root. Exact
configuration, exclusions, activation checks, and fingerprint inputs are
defined in [Layout and configuration](layout-and-config.md#docker-sandbox-and-local-tools).

For a selected working directory and command, the worker starts:

```text
sbx exec -i --workdir <cwd> <sandbox> /bin/sh -c <command>
```

The host-side worker is a helper process that keeps the command pipes and
session records. The selected `cwd`, passed explicitly to Docker Sandbox,
determines where the command runs; the helper's own working directory does not.
Docker Sandbox owns the command's VM, filesystem, process, and network
boundary. The selected `cwd` must remain inside the local root and outside every
exclusion.

## Tool operations

The JSON tool supports:

- `run`: start one command with optional `cwd`, `wait_ms`, and `terminal`;
- `interact`: send exact UTF-8 `input`, close stdin with `eof`, poll, or wait;
- `terminate`: request termination and optionally wait for a new state.

`wait_ms: 0` polls immediately. One call can return while the session continues.
The adapter provides pipes, so `terminal: true` is refused. A REPL, debugger,
server, or other long-running pipe process remains addressable through the
returned session handle.

## Identity and ordering

The launch Operation deterministically derives its session handle. Each
interact or terminate Operation has its own stable identity. Durable state below
`store/shell-sessions/` records:

- the exact launch plan and worker identity;
- current command and capture state;
- ordered control requests and acknowledgements;
- captured output segments and the consumed byte position;
- one bounded output-slice selection per Operation.

A client lock serializes control calls for one session. The worker processes
request files in sequence and writes one acknowledgement for each Operation.
Reconciliation finds an existing request or acknowledgement before sending
input or termination, so retry does not duplicate the logical control action.

The shell adapter also derives `shell:<session>` as its exclusion key. Runtime
therefore allows different sessions to overlap while serializing work for the
same session.

## Returned state

Every result reports one command state:

| state | meaning |
|---|---|
| `running` | the attached command may still run |
| `exited` | the attached process exited normally and its owned host process set closed |
| `terminated` | termination was conclusive at the configured execution boundary |
| `lost` | the worker cannot prove the command outcome or ownership completion |

`exit_code` is included when observed. `ownership_complete` records whether the
worker proved closure of its owned host process set and pipes.

Output capture separately reports:

- `complete`, for a contiguous captured byte stream;
- `incomplete`, with the first missing byte and bounded reason.

The attached process merges stderr into stdout. The worker writes ordered
durable segments. A result selects one bounded slice with `output_start`,
`output_end`, and `more_output`. Strict UTF-8 may be returned inline; binary or
larger data becomes an exact content reference.

The consumed position advances only after Runtime has a terminal `Returned`
Attempt for the Operation that received the slice. Restart recovery can
therefore redeliver an uncommitted slice without skipping accepted output.
Fully consumed segments are then eligible for removal and buffer reuse.

## Bounds and backpressure

The worker bounds command bytes, input bytes, unread captured output, one result
slice, one call's wait, and active sessions. Current host values are:

| resource | bound |
|---|---:|
| command | 65,536 UTF-8 bytes |
| one input | 65,536 UTF-8 bytes |
| unread output | up to 64 MiB and at most the referenced-content limit |
| one returned slice | up to 64 KiB and at most the referenced-content limit |
| one requested wait | 60 seconds |
| active sessions | 64 |

When the unread buffer is full, the worker stops draining the pipe. Normal pipe
backpressure then pauses further command output until committed slices release
space.

## Termination and recovery

The adapter uses `ReplayPolicy.AtMostOnce` with reconciliation. On recovery:

- launch derives the same session and returns its durable snapshot;
- an acknowledged control request returns the resulting snapshot;
- a queued request remains tied to the same Operation identity;
- an absent request is enqueued once;
- missing or conflicting ownership evidence returns `Indeterminate`.

The worker can conclusively own and terminate the local `sbx exec`
process tree. Docker Sandbox may continue the sandboxed command after that
client is killed, so a requested termination of the production binding is
reported as lost and becomes an indeterminate capability outcome. Natural
attached-process completion remains observable through its exit status.

A Runtime Attempt deadline ends the current wait without claiming that the
worker or sandboxed command stopped. Reconciliation later observes the same
session and control identity.

The portable Runtime backup excludes `store/shell-sessions/`.

## Related documents

| subject | document |
|---|---|
| backup preconditions | [Layout and configuration](layout-and-config.md#store-and-backup) |
| common capability lifecycle | [Tool interface](tool-interface.md) |
| process and network authority | [Process and network boundary](sandbox.md) |
