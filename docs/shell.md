# Durable shell

The `shell` tool normally runs commands in a configured Docker Sandbox.
Optional host execution runs approved commands on the backend machine.
It saves command identities, pipe state, and output to disk.
After host restart, execution stays paused. A new authorized query can inspect saved command state and output.
It does not restart the command.

## Activation

Production requires Linux or Android on x64 or arm64, Linux 5.4 or later, and `/usr/bin/setsid`.
A pidfd is a kernel handle for a process.
The kernel must allow pidfd operations and expose procfs for the helper's PID namespace.
The verified Docker Sandbox binding identifies its mounted workspace.
Exact configuration and activation checks are defined in [Layout and configuration](layout-and-config.md#docker-sandbox-and-local-tools).

For a selected working directory and command, the worker starts:

```text
sbx exec -i --workdir <cwd> <sandbox> /bin/sh -c <command>
```

The host-side worker is a helper process that keeps the command pipes and session records.
The worker passes the selected `cwd` explicitly to Docker Sandbox.
That `cwd` determines where the command runs.
The helper's own working directory does not select the command directory.
Docker Sandbox owns the command's VM, filesystem, process, and network boundary.
The host resolves relative `cwd` values against the Session working directory without inspecting host filesystem paths.
Docker Sandbox checks the directory and its accessibility.
A directory can exist only inside the sandbox.
Host file exclusions do not restrict commands.

## Tool operations

The JSON tool always describes these operations:

- `run` starts one command with optional `cwd` and `wait_ms`.
- `interact` sends exact UTF-8 `input`, closes stdin with `eof`, polls, or waits.
- `terminate` requests termination and optionally waits for a new state.

Every request needs `operation`.
`wait_ms` must be an integer from 0 through 60,000.
The schema identifies permitted fields for each operation; validation rejects other fields before execution.
A `run` request also needs a nonblank `command`.
`interact` and `terminate` need the `session` handle that `run` returned.
That handle belongs to the Galatea Session that launched the command.
Another Session cannot interact with or terminate it.
When output remains or the command is running, `next_read` provides arguments for another `interact` call.

The worker requests termination when its host exits or its owning run is cancelled.
Session closure also requests termination.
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
The wait ends after 60 seconds or at the current operation deadline, whichever occurs first.
`wait_ms` then bounds the snapshot wait.
It does not bound the command's lifetime.
One call can return while the session continues.

`eof` defaults to `false`.
If `cwd` is omitted, the command uses the Session's working directory.
The adapter provides pipes, not a terminal.
A REPL, debugger, server, or other long-running pipe process remains addressable through the returned session handle.

## Host execution

Backend configuration must enable `tools.host_execution` before host requests are available.
This also exposes shell without Docker; `run` defaults to the Docker target.
No sandbox failure automatically changes the execution target.

Call `run` with `target: "host"`, `command`, absolute backend `cwd`, `reason`, and `permissions: {"unrestricted": true}`.
`wait_ms` remains optional and controls process observation after approval.
The backend reviews and executes the retained command within this invocation.
The model does not receive or forward an approval token.

```json
{"operation":"run","target":"host","command":"uname -a","cwd":"/tmp","reason":"Inspect the backend operating system.","permissions":{"unrestricted":true},"wait_ms":1000}
```

Host actions use [shared tool review](tool-interface.md#shared-review), including its evidence, budgets, inspections, and failure behavior.

Set `tools.approval` to `user` for manual approval.
The running action presents a question with the backend hostname, exact action, launch command, workspace, directory, reason, and permission scope.
Manual questions permit 32,768 UTF-8 bytes, including the complete command, scope, and stdin.
Model review does not depend on question rendering.
Workspace paths permit 4,096 UTF-8 bytes.
Launch arguments must fit within 8,192 UTF-8 bytes.
`Deny` is the first choice; free text remains available.
Only the exact linked `Approve once` answer authorizes execution.
Ordinary chat messages and `ask_user` answers cannot substitute for that answer.
The original invocation resumes after approval, without another model turn.
The invocation deadline also bounds the approval wait.
A model-reviewed command cannot receive a manual answer.
Ordinary messages and Goal edits do not invalidate an explicit manual answer for the retained action.
While paused, approved actions wait without consuming authorization; resume rechecks authority before execution.
Cancel and Close invalidate pending actions, including answered approvals.

Approval covers command execution, not immutable snapshots of scripts or other referenced files.
Host commands require `permissions: {"unrestricted": true}` and run through `/bin/sh -c` with backend account permissions and inherited environment.
The command's `cwd` and Session workspace do not restrict its filesystem or network access.
Docker policy, local browsing roots, and local exclusions do not restrict host commands.
The reviewer sees this account scope before deciding.

Per-command `read`, `write`, and `network` grants are no longer executable.
Requests without explicit unrestricted access are refused before review; they never fall back to account-level execution.
Retained historical requests remain readable with their original scopes. The store format remains unchanged.
For bounded resource access, use the task's configured Docker mounts and network policy.
[Task resource scope](layout-and-config.md#task-resource-scope) defines configuration and change procedures.

```json
{"operation":"run","target":"host","command":"ps -ef","cwd":"/work/project","reason":"Inspect the user's host processes.","permissions":{"unrestricted":true}}
```

Runtime consumes authorization transactionally before process launch.
The grant belongs to this invocation, Session, and backend instance.
Launch failure or cancellation does not restore consumed authorization.

Command and stdin bodies remain in retained Call arguments; metadata stores only workspace or launch references.
History cleanup removes those bodies according to the [retention contract](memory.md#retention).
Issued host launch arguments remain protected while their Session is open, because subsequent stdin must retain the launch scope.
Closing the Session releases this protection.
Legacy duplicated action metadata counts toward the history budget and is removed with eligible arguments.

Session stop, Session closure, and backend restart invalidate pending reviews.
A pending host question closes when its invocation ends; recovery cannot restart it automatically.

The backend records review status separately from execution status.
Review status is `reviewing`, `awaiting_user`, `approved`, `denied`, `failed`, or `cancelled`.
Clients receive the status, reviewer, and rationale during execution and in retained history.
The successful tool result includes this decision alongside command output.
An approved review does not imply successful process launch or command completion.

Host results identify `execution_target: "host"`; ordinary results identify `execution_target: "sandbox"`.
Reviewed host results also include `execution_scope` with the workspace and permission profile.
Both return durable session handles and use the same output, cancellation, and ownership lifecycle.
Host `interact` with `input` or `eof: true` requires a nonblank `reason` and a separate review.
The review includes exact input bytes, EOF, original launch command, and retained account scope.
Input is limited to 4,096 UTF-8 bytes; its reason is limited to 1,024 UTF-8 bytes.
Approved input uses the existing process; it cannot add permissions or change environment.
Denied input or EOF is never delivered.
Output-only polling needs no new approval.
Older launches without retained resource scope cannot accept additional input.
Commands use pipes; PTY interaction is not implemented.

```json
{"operation":"interact","session":"<returned session>","input":"yes\n","reason":"Confirm the user-requested operation.","wait_ms":1000}
```

`terminate` remains available to stop an approved command.

## Identity and ordering

The launch Call deterministically derives its session handle.
Each interact or terminate Call has its own stable identity.
Docker state uses `store/shell-sessions/`; host state uses `store/host-shell-sessions/`.
Both directories record:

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

Before sending input or termination, the worker checks the request identity for an existing acknowledgement.
Duplicate delivery of that worker request does not repeat the control action.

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

After Runtime records a `Returned` result for the receiving invocation, the worker advances the consumed position.
A new authorized query can therefore read an uncommitted slice after restart.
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
It reads the launch cancellation boundary through a separate read-only connection.
Stop invalidates old launches even if the Session immediately resumes.

The worker creates its own operating system session to isolate host terminal signals.
The host retains a lifetime pipe to each worker.
When that pipe closes, the worker requests command termination.
Host cleanup closes every owned pipe and waits for the workers within the shared cleanup interval.
Host death also closes the pipe; worker failure can prevent cleanup.

Before launch, the worker checks kernel support for stable process handles and child waiting.
It adopts orphaned descendants and sends signals through [pidfd handles](https://man7.org/linux/man-pages/man2/pidfd_send_signal.2.html).
Cleanup continues with newly adopted children after their parents exit.
A new process group or session does not release child ownership.
Worker errors also start a bounded cleanup attempt; a forced worker kill can bypass it.

| condition | worker behavior |
|---|---|
| Normal child completion | Request termination and confirm cleanup before closing the assignment. |
| Child cancellation or inherited termination; root closure | Request termination. |
| Session pause while the host remains open | Keep command ownership. |
| Root Stop, including immediate Resume afterward | Request termination of commands from the cancelled run. |
| Host exit or loss of its lifetime pipe | Request termination and preserve output and observed state. |
| Ownership lookup failure | Request termination and record the failure. Do not infer that the Session ended. |

Cleanup does not wait for output consumption.
Before normal child closure, App checks that child's retained command handles, even when shell execution is disabled.
Commands share a five-second cleanup wait.

An unknown result pauses the child with its handle and reason; it cannot become a successful report.
Resume checks retained state again.
Cancellation reports cancellation without claiming that external effects stopped.

Captured output and termination evidence remain in worker records.
Ended Sessions cannot collect remaining output through model tools.
Session completion does not prove that external effects stopped.
The [execution-boundary rules](#invocation-recovery) below determine whether termination is conclusive.

### Invocation recovery

Interrupted external requests remain unknown and are not replayed.
The Session stays paused until explicit resume.
Use a new authorized shell query to inspect the retained command handle.
That query records a new observation and preserves the original unknown outcome.
Worker loss or stdin closure cannot prove that input was never delivered.
Missing or conflicting ownership evidence produces `Indeterminate`.

The worker can terminate the local `sbx exec` process tree and confirm it has stopped.
The command inside Docker Sandbox may keep running after that client is killed.
This termination path therefore reports `lost`, which the adapter returns as `Indeterminate`.
When ownership is incomplete, the operator must establish the external result at that boundary.
When the attached process exits on its own, the worker can still observe its exit status.

A Runtime operation deadline ends the current wait without claiming that the worker or sandboxed command stopped.
A later authorized query can inspect the same command session.

Portable backup copies available worker records into `store/evidence/` after excluding active local writers.
Unknown outcomes and unread saved output remain evidence; they do not block backup by themselves.
Restore keeps this evidence separate from live worker state and never replays commands.
The availability record and manifest identify included evidence and missing roots.
A user message cannot convert an unknown outcome into a confirmed return.
[Storage and backup](layout-and-config.md#store-and-backup) defines the executable commands.

If the worker record is missing, the outcome stays unknown.
A new query cannot reconstruct missing execution evidence.
