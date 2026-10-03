# Architecture

This document explains how Galatea runs tasks, saves work, and recovers after
interruption. Each subsystem document defines its detailed behavior.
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

Galatea receives messages and asks a model what to do. It executes the requested
tools and returns their results to the model. This loop continues until the
model can reply or needs more input. Galatea records work so the loop can resume
after interruption. An optional goal authorizes continued work across model
calls and restarts.

## Design principles

- **Let the model choose actions.** The model requests tools in the provider's
  native format. Runtime enforces permissions and budgets. Adapters enforce
  action preconditions. Tool results, files, and packages cannot grant authority
  or change requirements.
- **Check what happened before retrying.** A database transaction cannot cover
  an external action. Record the request before execution. Keep each attempt.
  If interruption leaves the result unknown, retain that uncertainty until
  evidence resolves it.
- **Keep one authoritative record of each fact.** SQLite stores requests,
  attempts, results, and the context shown to the model. Workspace files hold
  plans and notes. Provider response data preserves conversation continuity.
  Runtime derives other state from these records.
- **Keep work within resource limits.** Stable request prefixes support caching.
  Summaries and references keep long conversations within the context window.
  When content, concurrency, or cost limits prevent work, Runtime pauses or
  refuses it. Runtime does not silently discard the work or mark it complete.
- **Verify success.** The end of a model response does not prove task completion.
  Required checks must pass before a goal succeeds. These checks do not prevent
  progress updates or failure reports. Model reviews can still be wrong.
  Publication is a separate action that needs its own authorization.

Use [Evaluation](docs/evaluation.md) to compare prompting and context strategies.
Strategy changes must preserve permissions, recovery, protocol correctness,
and configured requirements.

## Records

Galatea saves four kinds of record:

| record | meaning |
|---|---|
| `Session` | A conversation with an identity, permissions, and an optional goal. |
| `Input` | A received message, result, control, summary, or instruction to continue, with its source. |
| `Call` | One request to a model, tool, or reply destination. |
| `Attempt` | One execution of a request, or one check of its external result. |

Galatea saves images, large tool results, and other referenced content separately
as **content objects**. A content digest identifies each object.

`position` is a history sequence number that increases across the store.
The sequence can contain gaps. When an Attempt outcome commits, the Attempt receives a new
position and enters history. In that transaction, a model response precedes its
requested tool Calls. A tool outcome precedes the result Input delivered to
the model.

A retry keeps the original Call identity and creates another Attempt.
This links the request to all its execution results. The
[adapter contract](docs/tool-interface.md#adapter-contract) determines whether a
retry is safe.

A **turn** is one model request and response, recorded through a Call and its
Attempts. One user task can require many turns. After a turn commits, Runtime
executes its requested tools and delivers its replies.

Runtime calculates Session state, Call state, and budget balance from committed
records. Runtime can save these calculations in the same transaction if it can
rebuild them. Executor capacity also includes unfinished underlying operations.
An operation can remain active after its Attempt times out.

A **principal** is the identity behind a request. It can represent a user,
an external system, or a parent Session. The **operator** runs Galatea and can
issue every control. An operator can also be a request's principal.

Runtime records its own actions, such as timer notifications, with their actual
source. It does not attribute these actions to a user. Request text cannot
establish identity or grant authority. Stored timestamps use UTC.

Persisted store formats have no migration layer or compatibility guarantee
between builds. The SQL schema includes a fixed record-format constraint.
Before it opens a store, Runtime compares its exact schema with the expected
schema. Runtime parses records with the current types. A schema or format
mismatch fails without changes to the store. Restart and backup recovery
require the same format.

## From input to result

```text
receive input -> call model -> commit response -> execute actions
                    ^                                  |
                    +----------- tool results ---------+
```

1. **Admit:** An App input adapter converts an external request into an Input.
   Runtime can also produce Inputs. Each Input has bounded content, a stable
   identity, and a principal. Admission validates the Input and applies any
   control to the Session. Runtime commits the Input before it acknowledges the
   source. Redelivery of the same Input finds its existing record.
2. **Claim a turn:** For a runnable Session, Runtime records a turn Call and its
   running Attempt. It then calls the provider outside the transaction.
   [Context and memory](docs/memory.md#request) defines request composition.
   Connected clients show streamed text as it arrives. Runtime saves that text
   only in step 3.
3. **Commit the turn:** One transaction stores the neutral items and native
   envelope. It admits complete tool calls as Calls and records text as reply
   Calls. It also marks the handled Inputs and charges usage to the budget.
   Malformed or truncated items become problems for the next model request.
4. **Execute Calls:** Runtime records a running Attempt before each Call performs
   I/O. It records the outcome afterward. Model-issued tool calls produce result
   Inputs. Reply receipts and Runtime work follow the
   [notification rules](docs/tool-interface.md#result-window).

Derived Inputs return to step 2. Control Inputs change what step 2 can do.
If an output or context limit interrupts a response, Runtime admits a
continuation for that turn. This also applies without a goal. Consecutive
repairs have a limit. At that limit, Runtime pauses work with a problem report.

Recovery deduplicates these continuations by source turn. It uses the same
principle for other derived Inputs.

## Sessions

A Session preserves a conversation's identity and execution settings across
turns and restarts. Its logical properties do not prescribe a database layout:

- **Identity and access:** The Session has a stable identity and a principal
  authorized to control it. Its binding selects a model, working directory,
  and access scope.
- **Reply destination:** The first Input establishes the root Session's principal
  and origin channel. Replies and goal updates return to that channel.
- **Optional work:** A goal authorizes continued work. A root token budget covers
  the root and its children. Ordinary conversations require neither.

Delegation creates a child Session with the same execution loop. The child
identity derives from the `delegate` Call. The child inherits the root principal
and reports to its parent. [Delegation](docs/subagents.md) defines child access
and coordination.

`bind` changes execution settings between turns without changing Session
identity. See [Provider boundary](docs/providers.md#envelope-validity).
The default file scope is the working directory within configured roots.
The working directory and allowed read/write paths remain separate.

If a control removes write access, tools from MCP mounts marked `writes` become
unavailable. Separately granted [plan-file access](docs/memory.md#notes) remains
available.

### Goals

A goal authorizes a Session to keep working across turns and restarts.
Ordinary conversations and delegated tasks can perform multiple steps without
a goal. The principal uses `goal` to set, revise, or clear a root goal.
A child brief can request continued work. Messages guide the task, but the
model cannot weaken the objective or required checks. Plans and notes do not
grant authority.

The working model uses ordinary tools to pursue the goal. It submits
`goal_decide` to wait, complete, or fail. A wait decision explains the needed
input or work and can name unfinished Calls. The tool cannot revise the
objective, requirements, or authority.

`goal_decide` must be the only tool in its response. This prevents completion
from racing sibling actions that the model has not observed. Runtime validates
the decision against its parent request, current revision, guidance, and
recorded evidence. Success requires the
[completion conditions](docs/tool-interface.md#completion-and-publication).
A pause or exhausted resource never counts as success.

During goal execution, the model requests checks through `check`. A natural stop
does not automatically run required checks or start a separate model assessment.
Ordinary children follow separate [reporting rules](docs/subagents.md#report).
If completion evidence is missing or stale, Runtime refuses completion and
returns the reason to the working model.

When an active goal stops naturally without a decision, Runtime records one
bounded automatic continuation for that stop. A waiting goal remains quiet
until useful input arrives or a named pending Call finishes.

Goal states are `active`, `waiting`, `completed`, `failed`, and `cancelled`.
A finished goal leaves its root Session open. A child returns its
[report](docs/subagents.md#report). Ordinary children report without a goal decision.

#### Updates and recovery

Each goal retains its objective, authorizing Input, revision, required checks,
and optional UTC deadline. It also retains its state, reason, evidence, and
continuation count. Runtime applies these rules:

- The request presents the recorded goal before its first turn, after revision,
  and after compaction. Goal text stays outside the stable instruction prefix.
  Continuation Inputs use one short instruction and do not repeat the objective.
- Creation commits the goal and its first continuation together. Revision
  replaces queued continuations with one for the new revision. It preserves
  compatible work. Each Call keeps its admitted revision. Old results can
  inform new work but cannot revive an old revision.
- The working model identifies obsolete work. Runtime enforces cancellation
  and permission changes. At most one goal continuation is ready per revision.
  Runtime consumes useful messages or results with that continuation to avoid
  an extra turn.
- The working model judges task progress and relevance. Runtime owns scheduling,
  limits, authority, and completion validation. [Evaluation](docs/evaluation.md)
  defines strategy comparisons. Ordinary conversations need no goal decision.
  Success without required checks remains unverified.
- Each decision belongs to the committed response that requested its native
  tool. Its model Attempt retains the request position after completion.
  A retry that composes a fresh request records that request's position.
  New guidance, newer model requests, or superseding check observations can
  invalidate decisions. Unrelated settled results do not invalidate them.
- A decision, its native receipt, and any goal notice commit together.
  A successful receipt remains in history without independently scheduling a
  model request. Runtime records each automatic continuation once for its
  source turn. Recovery does not reapply completed decisions or duplicate
  continuations.
- Automatic continuations and invalid decisions from current requests consume
  one shared allowance. At its limit, Runtime pauses work. Tool activity does
  not prove semantic progress. Ordinary tool-result turns and waiting neither
  consume nor replenish this allowance.
- `resume` resets the allowance. A new goal revision also resets the counter,
  but does not lift an existing pause. Token budgets and deadlines constrain
  the wider run. Output-limit repairs have a separate bounded retry count,
  including without a goal.

Completion or clearing removes queued continuations. Clearing records
`cancelled` but leaves admitted actions alone. Failure or explicit cancellation
also stops queued work for that revision and requests cancellation of active
work. Unknown effects still require reconciliation and appear in reports.
Waiting children can report blockers. Late results never reactivate an ended goal.

### Sessions and channels

An input adapter maps an external conversation to a root Session.
It saves the mapping with the first Input. The key includes a conversation
selector. Thus, one console or webhook token can address several Sessions.

Later Inputs with that key join the same Session. Replies and goal updates
identify the Session and return to its origin. Call controls can address
descendants of that root, but cannot cross into another channel.
The [client protocol](docs/client.md#inbound-objects) defines local selectors.

### Session state

Runtime determines Session state from its records. If several conditions apply,
the first matching row takes precedence:

| state | when |
|---|---|
| ended | A child delivered its report or was cancelled, or a root Session was closed. |
| blocked | The Session's turn or compaction Call is blocked. |
| paused | An explicit pause, insufficient token budget, or exhausted continuation allowance prevents dispatch. |
| running | A turn or compaction Attempt is running. |
| runnable | A useful Input is ready, or compaction has been requested. |
| idle | No useful Input or compaction request is ready. Pending completions can still arrive. |

A useful Input can be a message requesting a response, a non-pending tool result,
or a continuation. Context-only messages, pending acknowledgements, and control
notices accompany the next useful Input. Successful reply delivery does not
wake the model. See [Result window](docs/tool-interface.md#result-window).
Controls apply their state changes immediately. Results of cancelled work follow
the cancellation boundary below, even when they would otherwise be useful.

`pause` suspends new work. Runtime continues to record results and reconcile
effects. `resume` lifts explicit pauses and pauses caused by the continuation
limit. It cannot override an exhausted budget or deadline.

`cancel` records a control boundary at its committed `position`. It refuses
unstarted Calls and retires ready task Inputs. It cancels the goal and signals
running model and compaction requests. Responses committed before that boundary
remain in history. After the boundary, cancelled requests cannot commit actions,
summaries, or goal decisions, even if their responses have arrived.

Cancellation is a scheduling decision, not an execution outcome. A running
model Attempt retains its known outcome and usage. If Runtime cannot confirm
the outcome, it closes the Attempt as `Indeterminate`. The control settles the
Call without retry or blocking. Missing usage retains the budget reservation.
Only a request that never started can be `Refused` because of cancellation.

Initial native tool results remain available to pair with committed tool calls.
They cannot wake the model. Context presentations also remain available.
A cancelled model request does not consume these Inputs. New guidance can
therefore start a valid request without resuming the cancelled task.

Running tools finish or reconcile under their adapter contract. Runtime retains
their results and older deferred completions. These results cannot wake the
Session or schedule more task work. A later message can start new work and
inspect retained results through `status` and `recall`. Neither that message nor
`resume` revives the cancelled goal.

For a child, `cancel` ends the Session with a cancelled report. For a root,
`close` performs cancellation and then ends the Session. An ended root refuses
new external Inputs. A new selector starts a new Session. `limits.max_root_sessions`
counts root Sessions that have not ended.

## Inputs

Runtime accepts Inputs while a model or tool runs. Ordinary messages wait for
the next model request. They do not alter or cancel an active request.
Controls apply immediately under [Session state](#session-state). One turn can
handle several Inputs. Marking Inputs as handled preserves their history.

A message can supply context without requesting a response, such as a
[user-run shell result](docs/terminal-client.md#user-shell-commands).
Runtime records it on admission. The next otherwise-scheduled model request
includes it. It does not wake an idle Session or change an active request.
This delivery mode belongs to the Input's identity. Runtime does not infer it
from message text.

| kind | source | consumer |
|---|---|---|
| message | A principal, a parent using `delegate` steer, or a child reporting progress. | The model. |
| result | A Call outcome, pending acknowledgement, or deferred completion. | The model. |
| summary | A compaction turn. | Context construction replaces the covered history in model requests. |
| control | A principal, operator, or parent Session. | Session controls apply immediately. The model later receives a notice. |
| continuation | Goal creation or revision, natural goal stops, waiting-goal wakeups, or interrupted model output. | The model. |

Lifecycle controls are `pause`, `resume`, `cancel`, `close`, and `compact`.
A Session accepts them from its principal or an operator.
A parent Session can issue `pause`, `resume`, `cancel`, and `compact` for its child.
Resource and evidence controls are `goal`, `budget`, `bind`, and `resolve`.
A Session accepts these only from its principal or an operator.
The sole parent exception permits child-goal revision within the admitted
delegation scope.

Action confirmation follows [Tool authority](docs/tool-interface.md#authority).
A `steer` message retains the parent Session as its principal.
Control notices reach the model on its next turn.

Admission validates bounds, source, identity, and capacity. It deduplicates
Inputs by identity, Session, principal, kind, and content digest.
If an identity collision has a different meaning, admission refuses it.
An ended Session refuses Inputs except derived Inputs.

Derived Inputs contain results or summaries of already admitted Calls.
They are exempt from pending-Input capacity. Continuations follow the
[goal update rules](#updates-and-recovery).

## Calls

Model turns, compaction, tools, and replies share one Call lifecycle.
Runtime requests model work. The model requests tools and replies.
Runtime can also request checks, review children, and goal notices.
The [adapter contract](docs/tool-interface.md) defines each result.

Runtime derives Call state from Attempts and controls:

| state | meaning |
|---|---|
| admitted | Runtime recorded the Call. It runs when eligible. |
| running | An Attempt is running. |
| settled | Execution ended. A child report or timer notice can still be owed. |
| blocked | Normal execution cannot continue. Recovery or `resolve` must establish how to proceed. |

Runtime checks each requested Call separately. It commits accepted Calls with
the turn. Calls execute independently. The database transaction does not cover
external actions.

A Session runs at most one turn or compaction at a time.
Independent tools and other Sessions can run concurrently within the
[resource limits](#budgets-and-limits). Calls with the same exclusion key run
in `position` order. The [provider contract](docs/providers.md#turn) defines turn
retries. [Compaction](docs/memory.md#compaction) defines compaction fallback.

One scheduler owns each Execution's dispatch and completion state.
Background Attempt workers return results to that scheduler. They do not commit
completion or update scheduling state themselves. The scheduler records each
result and then advances child reporting. Until that maintenance completes,
execution remains busy.

If a completion transaction fails, the returned result remains in memory.
Cleanup can retry the commit without repeating adapter I/O. Streaming text and
observed usage use separate adapter paths.

The production execution loop owns recovery, scheduling, and shutdown for its
whole lifetime. It rejects concurrent or reentrant drivers.
Read-only work queries remain available during execution. They include newly
admitted database work before the next scheduler round. SQLite transactions
protect shared records and dispatch preconditions.

Each Session uses a separate task to prepare instruction and notes files.
During preparation, the scheduler can dispatch other Sessions.
Before it uses prepared files, Runtime checks the Session binding, presentation
epoch, and cancellation boundary. The presentation epoch identifies the current
presentation settings. If a boundary changed, it discards the
preparation. It then composes the request from current records.

Preparation does not claim an Attempt or reserve provider capacity.
Dispatch checks those limits afterward. The claim transaction checks the
captured cancellation boundary again. A concurrent cancel followed by new input
therefore cannot admit an old preparation.

If its stop token is cancelled or scheduling fails, the execution loop stops
dispatch. It waits for preparation and Attempt workers, then records their
available results before returning. The host waits for this lifecycle before
closing the store and adapters. When execution exits, the host stops accepting
client requests.

An operation can outlive the worker that records its timeout. Such operations
retain their unknown-effect and physical-capacity rules. Shutdown does not join
those underlying operations. It still waits for preparation and Attempt workers.

## Attempts and recovery

Recovery checks recorded evidence. An interrupted operation can already have
changed external state. Interruption alone therefore does not establish failure.
A confirmed result can finish a Call. Some Calls are safe to repeat even when
their results remain unknown.

**Reconciliation** checks the original external action without repeating it.
If an operation cannot safely repeat and its adapter cannot confirm the result,
the Call becomes blocked. A `resolve` control requires new evidence before it
settles or reopens the Call. See
[Operator resolution](docs/tool-interface.md#operator-resolution).

An Attempt deadline ends Runtime's wait. It does not prove that physical work
stopped. A late result can commit only while its exact Attempt remains running.

Startup loads configuration and acquires the store before recovery records
abandoned Attempts. Runtime marks those Attempts `Indeterminate` without invoking
adapters. App then activates the configured adapters and tools.
If configuration loading fails, startup does not reach abandonment recording.

Replay and reconciliation require the loaded adapter to match the recorded
contract fingerprint. Cancelled model Calls remain settled. Pending results
remain pending until completion or Attempt recovery. Runtime delivers due timer
notifications only while their completion remains owed.

A restored backup starts with every root Session paused until a `resume` control
arrives. The original store could still be running. These rules prevent recovery
from inventing turns, changing the meaning of old work, or racing a live copy.

## Context and memory

[Context and memory](docs/memory.md) defines request composition, compaction,
notes, recall, and retention. Compaction appends a summary that changes the
model's view. Source records remain available under the retention policy.

## Budgets and limits

A root Session can have a token budget. Before each model Attempt, Runtime
atomically reserves estimated input tokens and the output limit against that
budget. The calculation includes reservations held by children. If the
reservation does not fit, Runtime pauses that work without calling the provider.

A returned response settles the reservation only when both input and output
token counts are known and valid. Missing counts retain the charge.
A refusal releases the reservation. Failed or indeterminate Attempts retain
their charge. This includes increases from the input/output total observed
during execution.

Estimates do not impose a spending cap on the provider. If observed usage exceeds
the reservation, Runtime raises the charge. When the remaining budget cannot
cover another reservation, Runtime prevents further dispatch.

Tool Calls and executable checks have no token reservation. Their results consume
tokens through the model turns that read them. Children, retries, and compaction
charge the root. A `budget` control can raise the budget.
Work can resume when its reservation fits and no other pause reason remains.

A goal or assignment deadline stops new work for that task and its descendants.
It also requests cancellation of active work. Runtime records deadline exhaustion
and reports partial results. It does not claim success or confirm that external
work stopped. Uncertain effects still require reconciliation.

A child's deadline can be earlier than its parent's, but not later.
Extending a root deadline requires a `goal` control from the principal or operator.

Configuration limits concurrent model turns and running Calls per store.
It also limits root Sessions per store and pending Inputs per Session.
See [configuration](docs/layout-and-config.md#limits).

Runtime counts admitted and running work from its records.
Within the executor, a dispatched Call retains its slot until its underlying
work ends. This also applies after an Attempt deadline ends the wait.
Each Call occupies one slot across these states.

At the limit, Runtime refuses or delays new work. These limits do not restrict
the total number of tasks Galatea can complete over its lifetime.

## Local executor and clients

Each application data store has one executor process. The executor holds the
exclusive store lock and runs recovery and scheduling. Local clients share its
Unix socket.

If no ready executor exists, a client can start a candidate process.
The lock owner handles the socket and readiness. Contenders connect to that
owner. Only the lock owner can remove a stale socket.
The [client protocol](docs/client.md) defines the startup handshake and bounded
failure behavior.

Connections do not own work. A client disconnect does not cancel admitted Inputs
or interrupt Calls. An HTTP event stream ending also does not cancel admitted
work.

With idle exit enabled, the executor requires all local clients to disconnect
before it can exit. It also waits for runnable work, running work, future
retries, timers, and deferred work that still requires execution.
Paused, blocked, or user-waiting Sessions alone do not keep it alive.
A configured HTTP listener or explicit persistent hosting keeps it alive.

`open` is a stdio JSON Lines client of the same executor. Plain lines become
messages in that client's selected Session. A new local Session uses the
originating client's working directory unless the client supplies another
allowed `workdir`. An existing Session keeps its saved binding.
The backend's startup directory does not set every client's default.
`serve` provides explicit foreground hosting for persistent use.

Local clients carry operator authority. Remote principals enter through the
HTTP input adapter. The [client protocol](docs/client.md) defines wire objects.
The [terminal client contract](docs/terminal-client.md) defines stream presentation
and terminal interactions.

Monitoring tools can read history to produce metrics, logs, and alerts.
Deployment configuration controls those tools.

## Layers

| layer | owns |
|---|---|
| [Galatea.Core](src/Galatea.Core/README.md) | Record types, bounded content, pure admission and transcript rules, model-item validation, requested Calls, and goal evidence. |
| [Galatea.Runtime](src/Galatea.Runtime/README.md) | SQLite records, durable order, goal continuation, scheduling, Attempts, recovery, budgets, retention, and backup. |
| [Galatea.App](src/Galatea.App/README.md) | Configuration, credentials, model/call/input adapters, packages, backend processes and networks, automatic initialization, and shared host lifecycle. |
| [Galatea.Protocol](src/Galatea.Protocol/README.md) | Client wire types, codecs, and bounded line framing. |
| [Galatea.Terminal](src/Galatea.Terminal/README.md) | Terminal input, text editing, layout, cell frames, output changes, and command-process primitives. It has no Galatea dependencies. |
| [Galatea.Tui](src/Galatea.Tui/README.md) | Terminal rendering and interaction, client state, local commands, and local Git queries. |

Dependencies point inward:

```text
Galatea.App -> Galatea.Runtime -> Galatea.Core
Galatea.App ------------------> Galatea.Core
Galatea.App -> Galatea.Protocol <- Galatea.Tui -> Galatea.Terminal
Galatea.App -> Galatea.Tui (CLI composition)
```

This split keeps meaning independent of transport:

- Core has no database, provider, process, or network dependency.
- Runtime uses one lifecycle for turns and every other Call.
- App converts each external protocol at one boundary.
- The terminal client uses Protocol for backend communication and Terminal for
  its interface. Backend requests mediate its access to the agent store, model
  providers, and agent tools. Local commands and Git queries run on the client.
  They do not create agent Calls.
  [User shell commands](docs/terminal-client.md#user-shell-commands) define how
  users can share captured output with the agent.
- Reading or transporting a value does not grant authority to define or commit it.

## Extension boundaries

App connects external systems through adapters. It loads extensions from packages:

| direction | contract | examples |
|---|---|---|
| principal to agent | Input adapters produce sourced, bounded, deduplicated Inputs with a return channel. | Client protocol over stdio or socket, HTTP webhook. |
| agent to world | Call adapters execute recorded Calls with typed outcomes and a replay policy. | Files, shell, MCP, reply delivery. |
| agent to model | Model adapters handle one request and response with declared capabilities. | Responses, Messages, Chat Completions. |
| packages | Packages supply instructions and resources. | Skills and selected plugin Skills. |

App loads configured adapters, tools, and packages at startup.
The registry remains fixed until restart. There is no hot reload or registry
version history.

User configuration and durable state live in the selected user application
directory. The default is `~/.galatea`. A workspace's `.galatea/config.json` can
supply model and reasoning defaults for new local Sessions.
These defaults select within the activated provider. They cannot change
credentials, tools, or authority.

After configuration changes or restart, the admitted Session binding remains
authoritative. See [project configuration](docs/layout-and-config.md#project-configuration).
Calls retain their adapter fingerprint. A fingerprint mismatch blocks recovery.
Between turns, Session controls can narrow permissions or change bindings among
loaded capabilities.

Systems that coordinate independent agents integrate through adapters.
Inbound work enters through an input adapter. Outbound work uses a call adapter.
The protocol and lifecycle belong to App, not Core or another agent's store.

SQLite remains the durable authority for records. This applies to adapters
that run in process or communicate through MCP, HTTP, WebSocket, subprocesses,
or message brokers.

One application data directory forms one trust domain. Its Sessions share the
content store and `recall`. They can also access shared workspaces.
Separate tenants use separate OS accounts or isolated deployments.

Secrets in tool results enter the database. Secrets in notes remain in files
and can enter model requests. Restrict access through tool configuration and
sandbox policy. Deployment controls encryption at rest.
