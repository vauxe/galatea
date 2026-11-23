# Architecture

Galatea is a single-user harness around a language model. It keeps the conversation, runs tools, gates their effects, and lets the user interrupt and steer the work.
The model chooses its strategy and judges its progress. The harness supplies execution, context, permissions, and control.
[Implementation status](docs/status.md) records where the running code differs from this design.

## Derivation

Every mechanism traces to one of four facts and names the failure it prevents. A mechanism that cannot is removed.

| fact | consequence |
|---|---|
| F1. The model is a stateless function from context to text and tool calls. Its window is finite, its calls cost money, and content can mislead it. | The harness owns the conversation, bounds the context, shows spend, and gates effects. |
| F2. Only the harness acts. Many effects are irreversible and partly unobservable. | Record intent before an effect and its result after it. Never replay an effect automatically. |
| F3. The user holds authority and has limited attention. | The user can interrupt and stop work at any time. Permission rules and `Auto` mode reduce prompts. |
| F4. Processes crash, networks fail, and the world changes independently. | Persist the conversation. Recover interrupted effects as unknown. Retry only requests that provably did not start. |

Product features that do not follow from these facts stay outside the core and depend on it, never the reverse.
They include the terminal client, the avatar, shared hosts, MCP, Skills, and specific providers.

## Storage and compute

```text
storage (source of truth)                    compute (one stateless host)
  agent/agent.sqlite (WAL): messages,      Session loops and model requests
    sessions, tasks                            running tool processes
  agent/sessions/<id>/: attachments, saved     client connections and cancellation
    results, task output files                 caches derivable from storage
```

Storage holds everything needed to continue a Session: settings, messages, task records, task output, and spend.
It holds no policy. A host holds only live handles: model streams, tool processes, sockets, and cancellation tokens.
When the host exits or crashes, its live handles are lost. The store remains the source of truth.

One host serves an application data directory. Shared and standalone hosts take the same operating-system lock before opening the store.
The operating system releases it when the process exits. On startup, the host recovers every Session once. Running tasks become unknown and waiting or pending tasks become cancelled. The host never replays effects.

## Model

```text
Session ── settings (model, effort, working directory, tools, permission mode), spend, budget
        ── head ──> Message ──parent──> Message ──parent──> …   (a tree; rewind and fork branch from an earlier message)
Task     ── one tool invocation or child agent: pending | waiting | running | done, with an output file
```

A **Session** is one conversation with its settings. A child Session belongs to its parent and shares the parent's root.
A **message** is user or agent input, an assistant turn, a tool result, a compaction summary, or a harness notice.
Messages form a tree: the Session points at its head, and the active conversation is the walk from the head back to the latest summary.
Rewind moves the head to an earlier message; fork creates a new Session whose head is that message. Neither replays tools.
A **task** is one tool invocation or child agent. Its record holds the call, the permission state, the output file, and the outcome.

Session state is derived for display and never stored: idle, running, waiting for the user, or closed.

## Loop

A Session has at most one model step in flight. Tasks run independently in the background.

1. New input, a task notification, or a permission answer wakes the Session.
2. If the budget is spent, the host appends a notice and stops.
3. The step builds the request from the active conversation, a Session instruction snapshot, and ordered tools. Near the context window it first tries clearing old tool results from the request, then asks the model for a summary if more space is needed.
4. The provider streams the turn. Rate-limit and overload failures that did not start retry with bounded backoff.
5. The host appends the assistant turn, then decides each tool call: deny, ask the user, classify (`Auto`), or allow.
6. Allowed calls become tasks. The host runs them in batches and records a result per call: the finished outcome or a handle naming the task and its output file.
7. Input accepted during the step attaches at its end. A turn with calls starts another step. When a turn has no calls, a configured Stop hook can request a revision before the Session becomes idle.
8. A task that finishes after its handle was recorded appends a notification and wakes the Session.

Interrupt stops the current model step. Background tasks continue until the model or user stops them, the Session closes, or the host exits.
A permission prompt does not block the Session: the call's result is a handle, and approval starts the task.
A shell call can return a handle immediately with `background: true`. In the final batch, shell waits up to three seconds before returning a handle.
A child agent is a task that runs a child Session; its final answer is the task outcome.
The host owns the lifecycle points for [user-configured hooks](docs/execution.md#lifecycle-hooks). App runs the configured commands.
The host pins the tool-result cutoff in memory to preserve the request prefix across steps. Each cleared result points to its stored message ID.
SQLite retains the conversation and its tool results for rewind and read-only inspection through [`session_history`](docs/agent.md#session-history).
[Agent core](docs/agent.md) defines the exact contracts.

## Permissions

Tools declare what they do: read, edit, execute, sandboxed execute, agent, harness, or external.
Rules from user and host configuration allow, ask, or deny a tool or a tool with a path or command pattern.
The decision order is deny rules, the Plan restriction, ask rules, allow rules, then the permission mode's default.
Deny applies in every mode. `Plan` never permits edits or commands. `Auto` sends each undecided call to one classifier request; a block or a classifier failure asks the user.
Project files cannot grant authority. Tool output and file contents are evidence, never permission.

The agent shell requires the [OS workspace write sandbox](docs/execution.md#workspace-write-sandbox). Its commands run without a prompt except in `Plan` mode or under a rule.
By default, file tools may edit files inside the working directory after resolving links and checking protected paths.

## Clients

Clients submit messages and controls and present the results. The terminal client and the script interface are client forms.
An interactive launch attaches to the background host of the application data directory and starts it when none runs, as Claude Code does for background sessions.
That host outlives the terminal, accepts a bounded number of attached clients over a private Unix socket, and exits after an idle period with no clients and no active Sessions.
Leaving a client with running work asks whether to keep the work or stop it. Attached clients see the same conversation; each keeps its own drafts and view.
A script runs a headless host in its own process; exiting waits for accepted work and then stops it.
The shared host publishes its private endpoint in the application data directory. Attached clients share its Session state and receive its live notifications.
Each client owns its drafts, selection, and scroll position. A disconnected client keeps unsent drafts and cannot claim that input was accepted.
[Client protocol](docs/client.md) defines the wire messages.

## Persistence and recovery

SQLite in WAL mode holds three tables: Sessions, messages, and tasks. Files live under each Session's directory.
A user message is committed before its receipt is confirmed. A client message ID makes redelivery idempotent.
Input accepted while a model step runs is stored as queued and attached at the step's end, so provider tool-call pairing stays intact.
Nothing is deleted automatically; only an explicit delete removes a Session.
Backup and restore copy the database and Session directories while no host has the store open.

A task is recorded before it starts and settled when it ends.
Interruption between those writes leaves an unknown outcome, which recovery reports to the model instead of replaying.
Late results cannot rewrite a recorded outcome.

## Spend and limits

Budget is post-hoc accounting: a Session whose recorded spend reaches its budget starts no new model step. One step can overshoot.
Children charge their root. Spend is not an exact provider bill.
Fixed limits protect memory, context, and processes: host task concurrency, child depth, inline result size, response sizes, and client queues.
There are no count limits that protect no resource.

## Responsibilities and dependencies

`Galatea.Agent` is the core. `Galatea.App` supplies providers, tools, configuration, transports, and the clients, and depends on the core.
Compile-time dependencies point inward:

```text
Galatea.App -> Galatea.Agent
App.Tui -> App.Protocol
App.Tui -> App.Terminal
App.Tui -> App.Avatar
```

| source path | responsibility |
|---|---|
| `src/Galatea.Agent` | Core types, context and permission rules, store, recovery, backup, the Session loop, and the host |
| `src/Galatea.App/Common` | JSON, text, bounded I/O, local paths, application data directory, and subprocesses |
| `src/Galatea.App/Media` | Image type detection and image preparation |
| `src/Galatea.App/Providers` | Provider kinds, model adapters, capability catalog, and ChatGPT credentials |
| `src/Galatea.App/Tools` | File tools, sandboxed shell execution, lifecycle hook execution, MCP mounts and tool translation, and Skills |
| `src/Galatea.App/Transport` | Host discovery, Unix socket NDJSON, and in-process client connections |
| `src/Galatea.App/Backend` | Client protocol on the core host: projection, presentation, and composition |
| `src/Galatea.App` | Configuration and settings, maintenance and authentication commands, script client, host supervision, and program entry |
| `src/Galatea.App/Protocol` | Client wire types, codecs, and bounded framing |
| `src/Galatea.App/Terminal` | Input, editing, layout, cell drawing, frame output, and bounded output capture |
| `src/Galatea.App/Tui` | Client state, conversation presentation, and interaction |
| `src/Galatea.App/Avatar` | Optional character assets, animation, GPU rendering, and renderer process ownership |

App delegates MCP protocol handling to ModelContextProtocol.Core and ChatGPT OIDC signature and token validation to Microsoft.IdentityModel.JsonWebTokens.
App owns mount configuration, transport resource limits, and the OIDC checks specific to the ChatGPT registration.

The core has no dependency on App. Its decisions are pure modules (`Context`, `Permissions`, `Loop`, `HostState`, `Recovery.plan`); the `Host` and `Store` types own the effects.
Terminal has no client-protocol or conversation dependencies. Tui uses Protocol values and Terminal primitives without reaching the core.
[Client architecture](src/Galatea.App/Tui/README.md) owns client state and rendering; [Terminal avatar](docs/avatar.md) owns the renderer.
Add an assembly only for an independent consumer, packaging requirement, or dependency constraint that justifies its cost.

## Guarantees and limits

| boundary | supported property | limit |
|---|---|---|
| admission | Acknowledged input has a committed identity and payload. | Requires intact storage. |
| history | Messages distinguish requests, results, and sources. | History does not describe unobserved external changes. |
| host lifetime | One host serves a data directory. A crash releases its lock and startup settles interrupted work. | Clients reconnect to the shared host. |
| interrupt and stop | The current step stops; stopped tasks receive cancellation. | External effects and physical termination remain tool-specific. |
| recovery | Interrupted work is settled as unknown or cancelled. | Unknown effects require observation, not replay. |
| budget | No new step starts after spend reaches the budget. | One step can exceed it. |

## Evolution

Add a mechanism only for a named requirement with a concrete failure and an acceptance test.
Prefer an existing provider, tool, or execution-environment capability before adding harness policy.
Delete strategies and switches that no longer improve measured outcomes.
