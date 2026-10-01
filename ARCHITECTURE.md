# Architecture

This document explains how Galatea runs tasks, saves progress, and recovers
after interruption. Each subsystem document defines its detailed behavior.
[Implementation status](docs/status.md) records the gap between design and code.

Use [README.md](README.md) to run Galatea.

## System context

```mermaid
flowchart LR
    users["Users and external systems"]
    galatea["Galatea"]
    providers["Model providers"]
    tools["Tools and execution environments"]

    users -->|"messages and controls"| galatea
    galatea -->|"replies and status"| users
    galatea -->|"model request"| providers
    providers -->|"model response"| galatea
    galatea -->|"action request"| tools
    tools -->|"execution result"| galatea
```

Galatea receives messages, asks a model what to do, executes tools, and returns
their results to the model until it can reply or needs more input. It records
work so the loop can resume after interruption. A goal can keep the loop
working toward an objective across model calls and restarts.

## Design principles

- **Let the model choose actions.** The model reasons and requests tools using
  the provider's native format. Runtime enforces permissions and budgets;
  adapters enforce their action preconditions.
  Tool results, files, and packages cannot grant authority or change requirements.
- **Check what happened before retrying.** A database transaction cannot cover
  an external action. Record the request before execution and keep each attempt.
  If interruption leaves the result unknown, keep it unknown until evidence
  resolves it.
- **Keep one authoritative record of each fact.** SQLite stores requests,
  attempts, results, and the context shown to the model. Workspace files hold
  plans and notes. Provider-specific response data preserves conversation
  continuity. Other runtime state is derived from these records.
- **Keep work within resource limits.** Stable request prefixes support caching.
  Summaries and references keep long conversations within the model's context
  window. Limits on content, concurrency, and cost pause or refuse work when
  exhausted; they never silently discard it or mark it complete.
- **Verify success.** A model response ending does not prove the task is done.
  Required checks must pass before a goal succeeds. They never prevent progress
  updates or failure reports, and model reviews can still be wrong. Publishing
  an artifact is a separate action that needs its own authorization.

Use [Evaluation](docs/evaluation.md) to compare prompting and context strategies.
Changing a strategy must preserve permissions, recovery, protocol correctness,
and configured requirements.

## Records

Galatea saves four kinds of record to track work:

| record | meaning |
|---|---|
| `Session` | a conversation, including its identity, permissions, and optional goal |
| `Input` | a received message, result, control, summary, or instruction to continue, with its source |
| `Call` | a record of one request to a model, tool, or reply destination |
| `Attempt` | a record of one execution of that request, or a check of its external result |

Images, large tool results, and other referenced content are saved separately
as **content objects**, identified by their content digest.

`position` is a globally increasing history sequence number; gaps are allowed.
An Attempt receives a new position when its outcome commits and enters history.
Within that transaction, a model response precedes the tool Calls it requests;
a tool outcome precedes the result Input delivered to the model.

A retry keeps the original Call's identity and records the new execution in
another Attempt. This keeps the request and all its execution results together.
Whether a retry is safe depends on the [adapter contract](docs/tool-interface.md#adapter-contract).

A **turn** is one model request and response, recorded through a Call and its
Attempts. One user task may require many turns. After the turn commits,
Runtime executes the requested tools and delivers replies.

Session state, Call state, available capacity, and budget balance are calculated
from committed records. Runtime may save these calculations in the same
transaction, provided it can rebuild them from the records.

A **principal** is the identity behind a request: a user, external system, or
parent Session. The **operator** is the person running Galatea, authorized to
issue every control. An operator can also be a request's principal. Runtime
records its own actions, such as timer notifications, with their actual source;
it does not attribute them to a user. Request text cannot establish identity
or grant authority. Stored timestamps use UTC.

The new implementation starts with a new store and does not preserve old data
formats, APIs, or configuration. It has no migration or compatibility layer.
Runtime compares the exact SQL schema before opening a store and parses records
using the current types. A schema mismatch fails without modifying the store.
Restart and backup recovery operate within that format.

## From input to result

```text
receive input -> call model -> commit response -> execute actions
                    ^                                  |
                    +----------- tool results ---------+
```

1. **Admit.** An App input adapter converts an external request into an Input;
   Runtime can also produce one. Each Input has bounded content, a
   stable identity and a principal. Admission validates it, applies a control
   kind to the Session's control state, and commits it before acknowledging
   the source. Redelivery of the same Input finds its existing record.
2. **Claim a turn.** When a Session is runnable, Runtime records a turn Call
   and its running Attempt, then calls the provider outside any transaction.
   The request is composed under [Context and memory](docs/memory.md#request).
   Text the provider streams is shown to connected clients as it arrives and
   is not saved until step 3.
3. **Commit the turn.** One transaction stores the neutral items and the
   native envelope, admits each complete tool call as a Call, records the
   text as a reply Call, marks which Inputs the turn handled, and charges usage
   to the budget.
   A malformed or truncated item becomes a problem the model sees next turn.
4. **Execute Calls.** Each Call records a running Attempt before I/O. Its
   outcome is recorded. Model-issued tool calls return result Inputs; reply
   receipts and Runtime work follow the notification rules in
   [Tool interface](docs/tool-interface.md#result-window).

Derived Inputs return to step 2. A control Input changes what step 2 may do.
A response interrupted by its output or context limit admits a continuation
tied to that turn, even without a goal. Consecutive repairs are bounded and
pause with a problem at the cap. Recovery deduplicates these continuations by
source turn, just as it does other derived Inputs.

## Sessions

A Session keeps one conversation's identity and execution settings across turns
and restarts. These are logical properties, not a prescribed database layout:

- **Identity and access:** a stable identity, the principal authorized to control
  the Session, and its binding: model, working directory, and access scope.
- **Reply destination:** the first Input establishes the root Session's principal
  and origin channel. Replies and goal updates return there.
- **Optional work:** a goal enables continued work; a root token budget covers
  the root and its children. Ordinary conversations need neither.

Delegation creates a child Session using the same loop. Its identity derives
from the `delegate` Call, it inherits the root principal, and it reports to its
parent. [Delegation](docs/subagents.md) defines child access and coordination.

`bind` changes execution settings between turns without changing Session
identity; see [Provider boundary](docs/providers.md#envelope-validity).
The default file scope is the working directory within configured roots.
Working directory and allowed read/write paths remain separate. Removing write
access also removes MCP mounts marked `writes`; separately granted
[plan-file access](docs/memory.md#notes) remains available.

### Goals

A goal authorizes a Session to keep working across turns and restarts. Ordinary
conversations and delegated tasks can perform multiple steps without one.
The principal sets, revises, or clears a root goal through `goal`; a child brief
can request continued work. Messages guide the task, but the model cannot
weaken the objective or required checks. Plans and notes do not grant authority.

The working model submits `goal_decide` to continue, wait, complete, or fail.
A continuation names the next action; waiting names the input or unfinished
Calls needed. The tool cannot revise the objective, requirements, or authority.
It must be the only tool in its response, so completion cannot race sibling
actions the model has not observed. Runtime validates the decision against the
parent request, current revision, guidance, and recorded evidence. Success
requires the [completion conditions](docs/tool-interface.md#completion-and-publication).
Pausing or exhausting resources never counts as success.

Checks run when the model requests them through `check`; a natural stop does
not automatically run required checks or start a separate model assessment.
Missing or stale evidence refuses completion and returns the reason to the
working model. An active goal that stops without a decision receives one
bounded continuation reminder for that stop. Waiting goals remain quiet until
new useful input arrives or a named pending Call finishes.

Goal states are `active`, `waiting`, `completed`, `failed`, and `cancelled`.
A finished goal leaves the root Session open; a child returns its
[report](docs/subagents.md#report). Ordinary children report without a goal decision.

#### Updates and recovery

Each goal retains its objective, authorizing Input, revision, required checks,
optional UTC deadline, and state with a reason and evidence. Runtime applies
these rules:

- The request presents the recorded goal before its first turn, after revision,
  and after compaction. Goal text stays outside the stable instruction prefix.
- Creation commits the goal and its first continuation together. Revision
  replaces queued continuations with one for the new revision and preserves
  compatible work. Each Call keeps its admitted revision; old results may
  inform new work but cannot revive an old revision. The working model identifies
  obsolete work; Runtime enforces cancellation and permission changes.
- At most one continuation is ready per revision, naming the next action and
  reason. A useful message or result is consumed with it, avoiding an extra turn.
- The working model judges progress and relevance; Runtime owns scheduling,
  limits, authority, and completion validation. Strategy changes are tested
  through [Evaluation](docs/evaluation.md). Ordinary conversations need no
  goal decision. Success without required checks remains unverified.
- Each decision belongs to the committed response that requested its native
  tool. Its model Attempt retains a request position even after completion,
  including when a retry composes a fresh request. New guidance, a newer
  model request, changed cited results, or superseding check observations
  refuse stale decisions. Unrelated settled results do not invalidate them.
- The decision, tool completion, native receipt, continuation, and goal notice
  commit together. A successful receipt remains in history without
  independently scheduling a model request; the tracked continuation schedules
  further work. Recovery never reapplies a
  completed decision or duplicates its continuation.
- Progress cites recorded results; activity alone is not progress. Runtime
  caps continuations, invalid decisions from current requests, and
  missing-decision reminders without new progress, then pauses with a reason.
  Output-limit repairs have their own bounded retry count, including without a goal. `resume` permits
  another bounded run.

Completion or clearing removes queued continuations. Clearing records
`cancelled` but leaves admitted actions alone. Failure or explicit cancellation
also stops queued work for that revision and requests cancellation of active
work. Unknown effects still require reconciliation and appear in reports;
waiting children can report blockers. Late results never reactivate an ended goal.

### Sessions and channels

An input adapter maps an external conversation to a root Session and records
the mapping with the first Input. The key includes a conversation selector,
so one console or webhook token can address several Sessions. Later Inputs
with that key join the same Session; replies and goal updates return to its
origin and identify it. Call controls may address descendants of that root,
but cannot cross into another channel. Local selectors are defined in the
[client protocol](docs/client.md#inbound-objects).

### Session state

Runtime determines Session state from its records. If several conditions apply,
use the first matching row:

| state | when |
|---|---|
| ended | a child delivered its report or was cancelled, or a root Session was closed |
| blocked | its turn or compaction Call is blocked |
| paused | an explicit pause, insufficient token budget, or no-progress limit prevents dispatch |
| running | a turn or compaction Attempt is running |
| runnable | a useful Input is ready |
| idle | nothing useful is ready; pending completions may still arrive |

A ready Input is useful when it is a message requesting a response, a non-pending
tool result, or a continuation. Context-only messages, pending acknowledgements,
and control notices are consumed with the next useful Input. Successful reply
delivery does not wake the model; see
[Result window](docs/tool-interface.md#result-window). Controls apply their
own state changes immediately. Results of cancelled work follow the boundary
below even when they would otherwise be useful.

`pause` suspends new work; recording results and reconciling effects continue.
`resume` lifts explicit and no-progress pauses, but cannot override an exhausted
budget or deadline.

`cancel` records a control boundary at its committed `position`. It refuses
unstarted Calls, retires ready task Inputs, cancels the goal, and signals running
model and compaction requests. Responses committed before the
boundary remain history. After the boundary, a cancelled request cannot commit
actions, summaries, or continuation decisions, even if its response has arrived.

Cancellation is a scheduling decision, not an execution outcome. A running
model Attempt retains any known outcome and usage; if its outcome cannot be
confirmed, Runtime closes it as `Indeterminate`. Its Call is settled by the
control and is neither retried nor blocked. Missing usage keeps its budget
reservation. Only a request that never started may be `Refused` for cancellation.

Initial native tool results remain available to pair with already committed
tool calls, but cannot wake the model. Context presentations also remain
available. A cancelled model request does not consume these Inputs. New guidance
can therefore start a valid request without resuming the cancelled task.

Running tools finish or reconcile under their adapter contract. Their results
and older deferred completions remain recorded, but cannot wake the Session or
schedule further task work. A later message may start new work and inspect
those results through `status` and `recall`. Neither it nor `resume` revives
the cancelled goal.

`cancel` on a child ends it with a cancelled report. `close`
performs a `cancel` on a root Session and then ends it; an ended root Session
refuses new Inputs, and a new selector starts a new one. `limits.max_root_sessions`
counts root Sessions that have not ended.

## Inputs

Runtime continues accepting Inputs while a model or tool runs. Ordinary
messages wait for the next model request; they do not alter or cancel an
in-flight request.
Controls apply immediately under [Session state](#session-state). One turn
can handle several Inputs; marking them handled keeps their history intact.

A message may supply context without requesting a response, such as a
[user-run shell result](docs/client.md#user-shell-commands). It is recorded on
admission and included in the next otherwise-scheduled model request, without
waking an idle Session or changing an in-flight request. This delivery mode is
part of the Input's identity, not an instruction inferred from its text.

| kind | source | consumer |
|---|---|---|
| message | a principal through an input adapter, a parent through `delegate` steer, or a child reporting progress | the model |
| result | a Call: its settled outcome, a pending acknowledgement, or a deferred completion | the model |
| summary | a compaction turn | context construction; replaces the covered history in model requests |
| control | a principal, an operator, or a parent Session | the Session's control state, then the model as a notice |
| continuation | goal admission, interrupted model output, or a committed continuation decision | the model |

Control kinds fall in two classes. Lifecycle controls are `pause`, `resume`,
`cancel`, `close`, and `compact`; a Session accepts them from its principal,
an operator, or its parent Session. Resource and evidence controls are
`goal`, `budget`, `bind`, and `resolve`; a Session accepts them only from its
principal or an operator. The sole parent exception is revising its child's
goal within the admitted delegation scope. Action confirmation follows
[Tool authority](docs/tool-interface.md#authority). A `steer` message retains
the parent Session as its principal. Control notices reach the model on its
next turn.

Admission validates bounds, source, identity, and capacity. It deduplicates by
identity, Session, principal, kind, and content digest. A collision with
different meaning is refused. An ended Session refuses every Input except
derived ones. Derived Inputs, which are results and summaries of Calls already
admitted, are exempt from pending-Input capacity. Continuations follow the
[goal update rules](#updates-and-recovery).

## Calls

Model turns, compaction, tools, and replies use the same Call
lifecycle. Runtime requests model work; the model requests tools and replies.
Runtime can also request checks, review children, and goal notices. Their
[adapters](docs/tool-interface.md) define the result each produces.

Call state is derived from Attempts and controls:

| state | meaning |
|---|---|
| admitted | recorded; runs when eligible |
| running | an Attempt is running |
| settled | execution has ended; a child report or timer notice may still be owed |
| blocked | needs `resolve` with new evidence |

Runtime checks each requested Call separately and commits accepted Calls with
the turn. They execute independently; the database transaction does not cover
external actions.

A Session runs at most one turn or compaction at a time.
Independent tools and other Sessions can run concurrently within the
[resource limits](#budgets-and-limits). Calls sharing an exclusion key run in
`position` order. The [provider contract](docs/providers.md#turn) defines turn
retries, and [Compaction](docs/memory.md#compaction) defines its fallback.

Each scheduler round performs global child reporting and completed-task cleanup
once, then dispatches work within each Session. A standalone Session step also
performs that maintenance. Reconciliation queries are scoped to the Session
being dispatched. A stale request snapshot causes recomposition; insufficient
budget pauses dispatch. These decisions use typed failures, independently of
their diagnostic wording.

One scheduler owns each Execution's dispatch and completion state. Background
Attempts return their results to that scheduler; they do not commit completion
or update scheduling state themselves. The scheduler records each result and
keeps execution busy until it has advanced child reporting. A failed
transaction keeps the result in memory for another commit attempt without
executing the adapter again. Streaming text and observed usage retain their
separate adapter paths.

The production execution loop owns recovery, scheduling, and shutdown for its
whole lifetime. Concurrent or reentrant drivers are rejected rather than waiting
on a cross-Session transition lock.
Read-only work queries remain available during execution and include newly
admitted database work, even before the next scheduler round. SQLite
transactions still protect shared records and dispatch preconditions.

Instruction and notes files are prepared in a separate task for each Session.
The scheduler continues dispatching other Sessions while those files are read.
Before using the result, it checks the Session binding, presentation epoch, and
cancellation boundary, then composes the request from current records. A
changed boundary discards the preparation. Preparation does not claim an
Attempt or reserve provider capacity; dispatch checks those limits afterward.
The claim transaction also checks the captured cancellation boundary, so a
concurrent cancel followed by new input cannot admit an old preparation.
On cancellation or scheduler failure, the same execution loop stops dispatch,
waits for preparation and Attempt workers, and records their available results
before returning. The host awaits this lifecycle before closing the store and
adapters. It stops accepting client requests when execution exits. An underlying
operation that outlives its Attempt's timeout retains the existing unknown-effect
and physical-capacity semantics.

## Attempts and recovery

Recovery checks the recorded evidence. An interrupted attempt may already have
changed external state, so interruption alone does not establish failure:

- a confirmed result can finish a Call;
- a Call may be safe to repeat even when its result is unknown;
- reconciliation means checking the original external action without repeating it.

When no adapter can prove an at-most-once result, the Call becomes blocked. A
`resolve` control settles or reopens it only with new evidence; see
[Operator resolution](docs/tool-interface.md#operator-resolution).

An Attempt deadline ends Runtime's wait. It does not prove that physical work
stopped. A late result commits only while its exact Attempt is still running.

At startup, Runtime first records abandoned model Attempts as indeterminate
without calling a provider. App then loads the configured adapters and tools.
Runtime recovers Attempts only when the loaded adapter matches the recorded
contract fingerprint. Cancelled model Calls remain settled. Pending results
stay pending until completion or Attempt recovery. Runtime delivers due timers
only while their completion is still owed. A store restored from a backup starts with
every root Session paused until a `resume` control arrives, because the
original store may still be running. This order prevents recovery from
inventing a turn, running old work under new meaning, or racing a live copy.

## Context and memory

[Context and memory](docs/memory.md) defines request composition, compaction,
notes, recall, and retention. Compaction changes the model's view by appending a
summary, while the source records remain available under the retention policy.

## Budgets and limits

A root Session may carry a token budget. Before each model Attempt, Runtime
atomically reserves its estimated input tokens and output limit against the
root's remaining budget, including reservations held by children. If the
reservation does not fit, that work pauses without calling the provider.
Observed usage replaces that Attempt's reservation; missing usage keeps it.
Estimates are not a provider-enforced spending cap: any observed excess remains
charged and prevents further dispatch when the budget is insufficient.
Tool Calls and executable checks consume tokens only through the turns that read
their results, so they carry no reservation. Children, retries, and compaction
charge the root. A `budget` control raises the budget and
work may resume when its reservation fits and no other pause reason remains.

A goal or assignment deadline stops its new work and descendant work and
requests cancellation of active work. Runtime records
deadline exhaustion and reports partial results; it does not claim success or
that external work has stopped. Uncertain effects still reconcile. Children may
have an earlier deadline, never a later one than their parent's. Extending a
root deadline requires a principal's `goal` control.

Configuration limits concurrent turns per provider, running Calls and root
Sessions per store, and pending Inputs per Session. Runtime counts admitted
and running work from its records. Within the executor, dispatched Calls keep
their concurrency slots until the underlying work ends, even after an Attempt
deadline ends the wait. Each Call occupies one slot across these states.
Runtime refuses or delays new work at the limit. These limits do not
restrict how many tasks the agent can complete over its lifetime.

## Local executor and clients

Each application data store has one executor process. It holds the existing
exclusive store lock and runs recovery and scheduling. Local clients share its
Unix socket. A client may start a candidate when no ready executor exists; the
lock owner handles the socket and readiness, while contenders connect to it.
Only the lock owner may remove a stale socket. The startup handshake and
bounded failure behavior are defined by
[Client protocol and terminal client](docs/client.md).

Connections do not own work. Disconnecting a client does not cancel admitted
Inputs or interrupt Calls. With idle exit enabled, the executor exits only
after the last local client disconnects and no runnable or running work, future
retry, timer, or deferred work requires execution. Paused, blocked, or
user-waiting Sessions alone do not keep it alive. A configured HTTP listener
or explicit persistent hosting keeps it alive. An HTTP event stream ending
does not cancel admitted work.

The `open` command is a stdio JSON Lines client of the same executor. Plain
lines become messages using that client's selected Session and invocation
directory. A new local Session uses the originating client's working directory
unless it supplies another allowed `workdir`; an existing Session keeps its
saved binding. The backend's startup directory does not choose every client's
default. `serve` remains the explicit foreground host for persistent use.

Local clients carry operator authority. Remote principals enter through the
HTTP input adapter. [Client protocol and terminal client](docs/client.md) owns
the wire objects, stream presentation, and terminal behavior.

Monitoring tools can read the recorded history to produce metrics, logs, and
alerts. Their configuration belongs to the deployment.

## Layers

| layer | owns |
|---|---|
| [Galatea.Core](src/Galatea.Core/README.md) | record types, bounded content, admission rules, derived states, request composition, validation of neutral model items and requested Calls |
| [Galatea.Runtime](src/Galatea.Runtime/README.md) | the SQLite ledger, durable order, goal continuation, scheduling, Attempts, recovery, budgets, retention, and backup |
| [Galatea.App](src/Galatea.App/README.md) | configuration, credentials, model adapters, call adapters, input adapters, packages, processes, networks, automatic initialization, and shared host lifecycle |
| [Galatea.Protocol](src/Galatea.Protocol/README.md) | the client protocol: wire types, codec, and bounded line framing |
| [Galatea.Terminal](src/Galatea.Terminal/README.md) | terminal input, text editing, layout, cell frames, and output of changed cells; no Galatea dependencies |
| [Galatea.Tui](src/Galatea.Tui/README.md) | the terminal client |

Dependencies point inward:

```text
Galatea.App -> Galatea.Runtime -> Galatea.Core
Galatea.App ------------------> Galatea.Core
Galatea.App -> Galatea.Protocol <- Galatea.Tui -> Galatea.Terminal
Galatea.App -> Galatea.Tui (CLI composition)
```

This split keeps meaning independent of transport:

- Core has no database, provider, process, or network dependency.
- Runtime uses one lifecycle for turns and for every other Call.
- App converts each external protocol at one boundary.
- The terminal client uses Protocol for backend communication and Terminal for
  its interface. It reaches the store, a provider, or a tool only through
  objects the agent process admits.
- Reading or transporting a value does not transfer authority to define or
  commit it.

## Extension boundaries

App connects external systems through adapters and loads extensions from packages:

| direction | contract | examples |
|---|---|---|
| principal to agent | input adapter: sourced, bounded, deduplicated Inputs with a return channel | client protocol over stdio or socket, HTTP webhook |
| agent to world | call adapter: recorded Calls with typed outcomes and replay policy | files, shell, MCP, reply delivery |
| agent to model | model adapter: one request and response, declared capabilities | Responses, Messages, Chat Completions |
| packages | instruction and resource loading | Skills and selected plugin Skills |

App loads configured adapters, tools, and packages at startup. The registry
stays fixed until restart; there is no hot reload or registry version history.
User configuration and durable state live in the selected user application
directory, defaulting to `~/.galatea`. A workspace's `.galatea/config.json`
can supply model and reasoning defaults when a local operator creates a new
Session. These defaults select within the activated provider; they cannot
change credentials, tools, or authority. The admitted Session binding remains
authoritative after configuration changes or restart. See
[project configuration](docs/layout-and-config.md#project-configuration).
Calls retain their adapter fingerprint, and a mismatch blocks recovery.
Session controls can still narrow permissions or change bindings among loaded
capabilities between turns.

Systems that coordinate independent agents integrate through adapters:
inbound work enters through an
input adapter, and outbound work through a call adapter. Its protocol and
lifecycle belong to App, not to Core or another agent's store.

SQLite remains the durable authority regardless of whether an adapter runs in
process or communicates through MCP, HTTP, WebSocket, a subprocess, or a
message broker.

One application's data directory is one trust domain: its Sessions share
the content store and `recall`, and may access shared workspaces. Separate
tenants use separate OS accounts or isolated deployments.
Secrets in tool results enter the database; secrets in notes remain in files
and may enter model requests. Restrict access through tool configuration and
sandbox policy. Encryption at rest is a deployment responsibility.
