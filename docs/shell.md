# Shell

`shell` runs short commands and controls commands that continue after the first
tool call.

The model sees one stable session handle. PIDs, panes, containers, and backend
execution IDs remain implementation details.

## Operations

- **run** starts one command through the configured interpreter;
- **interact** sends exact input, closes input, polls, or waits for new output;
- **terminate** asks the backend to stop the complete process set owned by the
  session.

Each run uses its thread's working directory unless another permitted directory
is supplied. Terminal mode is requested only for programs that need a PTY and
is refused before launch when unavailable.

An interaction wait bounds the current tool call; session state governs the
command lifetime. A zero wait polls immediately. Input is sent byte for byte,
including whether it ends with a newline.

## Command State

One interaction observes:

- **running** with a session handle;
- **exited** with an exit code;
- **terminated**;
- **lost** with a reason.

A non-zero exit code records an observed process exit. `lost` records that the
backend cannot recover the command or establish how it ended.

Output capture is separate:

- **complete** means every byte observed so far was retained;
- **incomplete** records the first missing byte and reason.

Complete capture says nothing about output a running command may produce
later. Once loss occurs, later observations keep it visible.

A confirmed running command is a running tool call. Once its handle is durably
recorded, the launch invocation has `returned` and its settlement is
`may_still_run`; later input, output, stop, and recovery address the recorded
session. If the running handle cannot be recorded, the invocation is
`uncertain` and settlement remains `may_still_run`.

`lost` describes a session that can no longer be recovered. It does not rewrite
a previously returned invocation. Settlement remains `may_still_run` unless the
backend proves that the complete owned process set stopped.

## Sessions

Each run starts a fresh interpreter process. Interpreter variables, aliases,
functions, and current directory do not leak into later runs. Filesystem and
other external effects may persist. A command's `cd` does not change the
thread's default working directory.

To preserve interpreter state, start a long-lived shell, REPL, debugger, or
server and continue through its handle.

A session owns only resources its backend can identify and control:

- one process set;
- pipes or a PTY;
- retained output;
- current command state;
- committed output-consumption position.

Calls on one session are ordered. Calls on separate sessions overlap only when
conflict analysis proves their effects can safely overlap. An unconfined shell
normally has a broad filesystem and process scope.

An interpreter exit proves only that interpreter's state. Settlement becomes
`proven_stopped` only when the backend owns and proves termination of the full
process set covered by the action. Detached or otherwise unowned work remains
`may_still_run` and retains its conflict scope.

Each session has finite lifetime, retained output, interaction, and termination
limits. Reaching a limit follows the configured stop or capture policy. Failure
to prove termination leaves the session `lost` and settlement
`may_still_run`; the process is never silently forgotten.

## Output

The backend drains command output into durable bounded storage without waiting
for the model to poll.

Retained output:

- preserves the byte order observed by the backend;
- survives the restarts covered by the adapter's recovery contract;
- advances its consumption position only after the corresponding result is
  accepted;
- represents truncation as explicit loss.

Pipe mode may merge stdout and stderr in observed order but cannot claim causal
order between the two operating-system streams. Terminal mode has one PTY
stream.

Bounded valid text may be returned directly. Binary or larger output uses an
exact content reference. Output is evidence. The model receives it only when
selected for context, and goal completion requires separate evidence or
judgment.

## Events and Waiting

When a running session exits, terminates, or becomes lost, the adapter emits
one sourced event. The event identifies the session and state; retained output
loads only when selected.

This lets the agent react without model polling. Recovery may reproduce the
same event identity but cannot create a second logical event. Output alone does
not create an event unless the agent asked to wait for it.

## Recovery

Launch, input, and termination are non-repeatable by default. Before backend
I/O, each call records:

- a stable identity;
- the exact request;
- current session state;
- adapter and recovery behavior;
- permission, conflicts, and reserved resources.

Recovery addresses the same backend resource and retained output. Seeing a PID
alone does not prove identity; the backend must bind its private process
identity to the Galatea session.

After interruption:

- a confirmed running session restores the same handle;
- a confirmed terminal session returns remaining retained output;
- confirmed inability to recover returns `lost`;
- missing proof before session transfer leaves launch `uncertain` and
  settlement `may_still_run`.

Recovery never launches a replacement, invents an exit code, or skips accepted
output. A call may be retried only when the backend can deduplicate its stable
identity or prove that repetition is safe.

## Deliberate Scope

The minimal shell has no terminal resize, panes, windows, screen snapshots,
job-control protocol, or PID operations.

[Tool Interface](tool-interface.md) defines the common lifecycle.
[Sandbox Boundary](sandbox.md) defines confinement separately.
