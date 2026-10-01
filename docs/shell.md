# Durable shell

The `shell` tool runs commands in a configured Docker Sandbox. It saves command
identities, pipe state, and output to disk. If the Galatea host loop restarts,
it can reconnect to the same command session.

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

The launch Call deterministically derives its session handle. Each
interact or terminate Call has its own stable identity. Durable state below
`store/shell-sessions/` records:

- the exact launch plan and worker identity;
- current command and capture state;
- ordered control requests and acknowledgements;
- captured output segments and the consumed byte position;
- one bounded output-slice selection per Call.

A client lock serializes control calls for one session. The worker delivers
input requests in sequence and writes one acknowledgement for each Call.
Input may queue while the worker starts, including after an immediate `run`
result; the worker delivers it when the command pipes are ready.
An input write waiting for pipe capacity leaves the control loop available
to process termination. Termination closes stdin and interrupts the pending
write; input that may have been delivered partially remains indeterminate.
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
| `exited` | the attached process exited normally and all host processes managed by the worker have ended |
| `terminated` | termination was conclusive at the configured execution boundary |
| `lost` | the worker cannot confirm the command result or that all processes and pipes it manages have closed |

`exit_code` is included when observed. `ownership_complete` records whether the
worker confirmed that all host processes and pipes it manages have closed.

Output capture separately reports:

- `complete`, for a contiguous captured byte stream;
- `incomplete`, with the first missing byte and bounded reason.

The attached process merges stderr into stdout. The worker writes ordered
durable segments. A result selects one bounded slice with `output_start`,
`output_end`, and `more_output`. Strict UTF-8 may be returned inline; binary or
larger data becomes an exact content reference.

The consumed position advances only after Runtime has a terminal `Returned`
Attempt for the Call that received the slice. Restart recovery can
therefore redeliver an uncommitted slice without skipping accepted output.
Fully consumed segments are then eligible for removal and buffer reuse.

## Bounds and backpressure

The worker bounds command bytes, input bytes, unread captured output, one result
slice, one call's wait, and active sessions. Current host values are:

| resource | bound |
|---|---|
| command | 65,536 UTF-8 bytes |
| one input | 65,536 UTF-8 bytes |
| unread output | up to 64 MiB and at most the referenced-content limit |
| one returned slice | up to 64 KiB and at most the referenced-content limit |
| one requested wait | 60 seconds |
| active sessions | 64 |

When the unread buffer is full, the worker stops draining the pipe. Normal pipe
backpressure then pauses further command output until committed slices release
space. Termination does not wait for that consumption: the worker preserves
captured segments and marks capture incomplete if the full buffer prevents it
from observing the end of the pipe.

## Termination and recovery

The adapter uses `ReplayPolicy.AtMostOnce` with reconciliation. On recovery:

- launch derives the same session and returns its durable snapshot;
- an acknowledged control request returns the resulting snapshot;
- a queued request remains tied to the same Call identity; losing its worker
  or closing stdin cannot prove that the original input was never delivered;
- an absent request is enqueued once;
- missing or conflicting ownership evidence returns `Indeterminate`.

The worker can terminate the local `sbx exec` process tree and confirm it has
stopped. The command inside Docker Sandbox may keep running after that client
is killed. This termination path therefore reports `lost`, which the adapter
returns as `Indeterminate`. When the attached process exits on its own, the
worker can still observe its exit status.

A Runtime Attempt deadline ends the current wait without claiming that the
worker or sandboxed command stopped. Reconciliation later observes the same
session and control identity.

The portable Runtime backup excludes `store/shell-sessions/`. The backup command
refuses running or blocked shell Calls, including command checks, even when a
worker has exited without output. Commit or resolve their outcomes before
backing up. Reconciliation cannot launch a command whose worker record is
missing: it keeps the outcome unknown until the principal supplies evidence.
Reconciliation reads existing worker evidence even after the Session's scope
narrows or its working directory disappears; it cannot start a new command.
