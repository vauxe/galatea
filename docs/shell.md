# Durable shell

The `shell` tool runs commands in a configured Docker Sandbox.
It saves command identities, pipe state, and output to disk.
If the Galatea host loop restarts, the adapter can reconnect to the same command session.

## Activation

Production requires Linux or Android with `/usr/bin/setsid` and a verified Docker Sandbox binding whose workspace is the local file root.
Exact configuration, exclusions, activation checks, and fingerprint inputs are defined in [Layout and configuration](layout-and-config.md#docker-sandbox-and-local-tools).

For a selected working directory and command, the worker starts:

```text
sbx exec -i --workdir <cwd> <sandbox> /bin/sh -c <command>
```

The host-side worker is a helper process that keeps the command pipes and session records.
The worker passes the selected `cwd` explicitly to Docker Sandbox.
That `cwd` determines where the command runs.
The helper's own working directory does not select the command directory.
Docker Sandbox owns the command's VM, filesystem, process, and network boundary.
The selected `cwd` must remain inside the local root and outside every exclusion.

## Tool operations

The JSON tool supports three operations:

- `run` starts one command with optional `cwd`, `wait_ms`, and `terminal`.
- `interact` sends exact UTF-8 `input`, closes stdin with `eof`, polls, or waits.
- `terminate` requests termination and optionally waits for a new state.

Every request needs `operation`.
A `run` request also needs a nonblank `command`.
`interact` and `terminate` need the `session` handle that `run` returned.
That handle belongs to the Galatea Session that launched the command.
Another Session cannot interact with or terminate it.
The worker requests termination when the owning Session ends.
See [Session lifetime](#session-lifetime) for inherited cancellation and uncertain termination.

For example, start a pipe command that echoes its input:

```json
{"operation":"run","command":"cat","wait_ms":0}
```

The result contains a `session` handle and a snapshot of command and output state.
To send a line, substitute the returned handle for `<returned-handle>` below.
This request also closes stdin:

```json
{"operation":"interact","session":"<returned-handle>","input":"hello\n","eof":true,"wait_ms":1000}
```

The captured output includes `hello` once the command consumes it.
If the command still runs or `more_output` is true, poll with `interact` and the same handle.
Omit `input` and `eof`.
To request termination of a running command, send this request:

```json
{"operation":"terminate","session":"<returned-handle>","wait_ms":1000}
```

`wait_ms` defaults to `0`.
This value observes the snapshot without a further wait.

For input, EOF, or termination, the adapter first waits for the control acknowledgement.
The wait ends after 60 seconds or at the current Attempt deadline, whichever occurs first.
`wait_ms` then bounds the snapshot wait.
It does not bound the command's lifetime.
One call can return while the session continues.

`eof` and `terminal` default to `false`.
If `cwd` is omitted, the command uses the Session's working directory.
The adapter provides pipes.
The adapter refuses `terminal: true`.
A REPL, debugger, server, or other long-running pipe process remains addressable through the returned session handle.

## Identity and ordering

The launch Call deterministically derives its session handle.
Each interact or terminate Call has its own stable identity.
Durable state below `store/shell-sessions/` records:

- The worker saves the exact launch plan and worker identity.
- The worker saves the current command and capture state.
- The worker saves ordered control requests and acknowledgements.
- The worker saves captured output segments and the consumed byte position.
- The worker saves one bounded output-slice selection per Call.

Host and worker records use the current field contracts without separate format numbers.
State revisions and control sequences still reject stale observations and order control delivery.

A client lock serializes control calls for one session.
The worker delivers input requests in sequence and writes one acknowledgement for each Call.
While the worker starts, input may queue, including after an immediate `run` result.
When the command pipes are ready, the worker delivers that input.

An input write waiting for pipe capacity leaves the control loop available to process termination.
Termination closes stdin and interrupts the pending write.
If the worker may have delivered input partially, its outcome remains indeterminate.

Before sending input or termination, reconciliation searches for an existing request or acknowledgement.
A retry does not duplicate the logical control action.

The shell adapter also derives `shell:<session>` as its exclusion key.
Runtime allows different sessions to overlap.
It serializes work for the same session.

## Returned state

Every returned snapshot reports one command state:

| state | meaning |
|---|---|
| `running` | the attached command may still run |
| `exited` | the attached process exited normally and all host processes managed by the worker have ended |
| `terminated` | termination was conclusive at the configured execution boundary |
| `lost` | the worker cannot confirm the command result or that all processes and pipes it manages have closed |

When the worker observes an exit code, the snapshot includes `exit_code`.
Before it reports `ownership_complete: true`, the worker must close its managed host processes and pipes.
The worker must also have conclusive evidence at the configured execution boundary.

Output capture separately reports:

- `complete` identifies a contiguous captured byte stream.
- `incomplete` identifies the first byte with uncertain capture and supplies a bounded reason.

The attached process merges stderr into stdout.
The worker writes ordered durable segments.
A result selects one bounded slice with `output_start`, `output_end`, and `more_output`.
The adapter can return strict UTF-8 inline.
Binary or larger data becomes an exact content reference.

After Runtime records a terminal `Returned` Attempt for the receiving Call, the worker advances the consumed position.
Restart recovery can therefore redeliver an uncommitted slice without skipping accepted output.
The worker can then remove fully consumed segments and reuse their buffer space.

## Bounds and backpressure

The worker bounds command bytes, input bytes, unread captured output, one result slice, one call's wait, and active sessions.
Current host values are:

| resource | bound |
|---|---|
| command | 65,536 UTF-8 bytes |
| one input | 65,536 UTF-8 bytes |
| unread output | 64 MiB, the current referenced-content limit |
| one returned slice | 64 KiB |
| one requested wait | 60 seconds |
| active sessions | 64 |

When the unread buffer is full, the worker stops draining the pipe.
Normal pipe backpressure then pauses further command output until committed slices release space.
Termination does not wait for consumption.
The worker preserves captured segments.
If the full buffer prevents observation of the pipe's end, the worker marks capture incomplete.
Stopping blocked capture after a confirmed natural exit preserves the command's exit state.

## Termination and recovery

### Session lifetime

A command belongs to its launching Session, even after the launch Call settles.
The worker checks the owner's committed state before launch and approximately once per second afterward.
It uses a separate read-only connection, so checks continue without the backend.

| condition | worker behavior |
|---|---|
| Child completion, cancellation, or inherited termination; root closure | Request termination. |
| Session pause or backend restart | Keep command ownership. |
| Root task cancellation | Keep root commands; request termination for existing child assignments. |
| Ownership lookup failure | Request termination and record the failure. Do not infer that the Session ended. |

Cleanup does not wait for output consumption or delay Session reports.
Captured output and termination evidence remain in worker records.
Ended Sessions cannot collect remaining output through model tools.
Session completion does not prove that external effects stopped.
The [execution-boundary rules](#attempt-recovery) below determine whether termination is conclusive.

### Attempt recovery

The adapter uses `ReplayPolicy.AtMostOnce` with reconciliation.
During recovery, the adapter uses these rules:

- Launch derives the same session and returns its durable snapshot.
- An acknowledged control request returns the resulting snapshot.
- A queued request retains the same Call identity.
  Worker loss or stdin closure cannot prove that the original input was never delivered.
- The adapter enqueues an absent request once.
- Missing or conflicting ownership evidence produces `Indeterminate`.

The worker can terminate the local `sbx exec` process tree and confirm it has stopped.
The command inside Docker Sandbox may keep running after that client is killed.
This termination path therefore reports `lost`, which the adapter returns as `Indeterminate`.
When ownership is incomplete, the operator must establish the external result at that boundary.
When the attached process exits on its own, the worker can still observe its exit status.

A Runtime Attempt deadline ends the current wait without claiming that the worker or sandboxed command stopped.
Reconciliation later observes the same session and control identity.

The portable Runtime backup excludes `store/shell-sessions/`.
The backup command refuses running or blocked shell Calls, including command checks, even when a worker has exited without output.
Before you create a backup, commit or resolve those outcomes.

If the worker record is missing, reconciliation cannot launch the command.
Its outcome remains unknown until the principal supplies evidence.
Even after scope narrowing or working-directory removal, reconciliation reads existing worker evidence.
Reconciliation cannot start a new command.
