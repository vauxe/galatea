# Shell

`shell` runs a command and controls it through a stable durable session handle.
The current adapter is a Linux pipe adapter and is explicitly `unconfined`.

## Activation Boundary

The adapter requires Linux or Android and `/usr/bin/setsid`. Configuration
selects one existing absolute interpreter program and a fixed argument prefix.
Each `run` appends the command as the final argument.

The configured local root and exclusions govern the starting working
directory. The command itself runs with the host process's filesystem, process,
environment, and network authority. The adapter provides pipes rather than a
terminal.

Every command has a supervisor process. The supervisor starts a fresh process
group through `setsid`, enables Linux child-subreaper behavior, and tracks its
process identity with PID plus `/proc` start ticks. It controls the root process
and adopted descendants as one owned process set.

## Operations

The tool accepts three operations:

- `run` starts one command with optional `cwd` and `wait_ms`;
- `interact` sends exact UTF-8 input, closes stdin with `eof`, polls, or waits
  for output or a terminal state;
- `terminate` requests termination of the owned process set and optionally
  waits for the observed state.

`wait_ms` bounds one tool call. A zero value polls immediately. A session can
continue after a call returns. Each `run` starts a fresh interpreter process;
interpreter variables and `cd` state remain within that session. A long-lived
REPL, debugger, or server stays addressable through its handle.

The pipe adapter accepts `terminal: false`. Commands that require terminal
semantics use another configured adapter.

## Durable Identity and Ordering

The `run` operation identity deterministically derives the session handle. Each
`interact` and `terminate` operation keeps its own stable identity. Session
files under `store/shell-sessions/` contain the exact launch, worker identity,
state, ordered requests, acknowledgments, output observations, and consumed
output position.

One client lock serializes control calls for a session. The supervisor processes
request files in sequence and records one acknowledgment per operation
identity. Repeating an already queued or acknowledged control operation cannot
send its input or termination request a second time.

## State and Evidence

Every result reports one command state:

| state | meaning |
|---|---|
| `running` | the owned process set may still run |
| `exited` | the root process exited and ownership completed |
| `terminated` | termination was requested and ownership completed |
| `lost` | the adapter cannot prove the current process outcome or complete ownership |

`exit_code` is reported when observed. `ownership_complete` records whether the
supervisor proved that the owned process set and output pipes closed.

Output capture has a separate state:

- `complete` retains every byte observed so far;
- `incomplete` records the first missing byte and a bounded reason.

Stdout and stderr are drained concurrently into one retained byte stream. The
stream preserves the order in which the supervisor captured bytes. Each tool
observation returns a bounded slice with `output_start`, `output_end`, and
`more_output`.

Strict UTF-8 output may be returned inline. Binary or larger output becomes an
exact content reference. The consumed position advances only after Runtime has
a `Returned` observation for the operation that received the slice. Recovery
therefore cannot silently skip accepted output.

## Bounds and Stop Policy

The activated worker applies finite bounds to command bytes, input bytes,
retained output, one returned slice, wait time, session lifetime, control
requests, and session count. Current host defaults include a 60-second maximum
wait per call, a 24-hour session lifetime, 4,096 control requests per session,
and 64 retained sessions.

Reaching the retained-output bound changes capture state to `incomplete` while
the supervisor continues to control the process. Reaching session lifetime
starts termination. The supervisor sends a graceful signal first, escalates to
a kill signal, and records `lost` if complete termination cannot be proved.

## Recovery

The shell handler uses `AtMostOnce` and implements reconciliation:

- a repeated launch derives the same session and reads its durable snapshot;
- an acknowledged input or termination returns the resulting snapshot;
- a queued control request remains tied to the same operation identity;
- an absent control request can be enqueued once;
- missing or mismatched ownership evidence returns an uncertain result.

Runtime records an attempt before invoking the handler. On restart it gives the
same operation and identity to reconciliation. A conclusive snapshot settles
the operation. A bounded Runtime deadline can end the current wait while the
durable supervisor continues enforcing its own session bounds; the operation
remains available for later reconciliation.

[Tool Interface](tool-interface.md) defines the common lifecycle.
[Process and Network Boundary](sandbox.md) defines host authority.
