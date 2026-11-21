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
storage (source of truth)                    compute (stateless hosts, any number)
  agent/agent.sqlite: sessions, messages,      Session loops and model requests
    tasks                                      running tool processes
  agent/sessions/<id>/: attachments, saved     client connections and cancellation
    results, task output files                 caches derivable from storage
```

Storage holds everything needed to continue a Session: settings, messages, task records, task output, and spend.
It holds no policy. A host holds only live handles: model streams, tool processes, sockets, and cancellation tokens.
Losing a host loses those handles and nothing else; its in-flight effects become unknown when another host recovers the Session.

Several hosts can open one application data directory at once.
Each root Session and its descendants run in at most one host.
A host owns a root while it holds that root's operating-system lock; the operating system releases the lock when the host exits or crashes.
Any host can claim an unowned root from storage alone. Claiming settles interrupted work: running tasks become unknown and waiting or pending tasks become cancelled. Nothing is replayed.
Hosts read history and task output for every Session, but only the owning host appends to one.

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
3. The step builds the request from the active conversation and an instruction prefix. Near the context window it first appends a summary.
4. The provider streams the turn. Rate-limit and overload failures that did not start retry with bounded backoff.
5. The host appends the assistant turn, then decides each tool call: deny, ask the user, classify (`Auto`), or allow.
6. Each allowed call becomes a running task. The step waits up to the tool's inline window, then records a result per call: the finished outcome, or a handle naming the task and its output file.
7. Input accepted during the step attaches at its end. A turn with calls starts another step; a turn without calls leaves the Session idle.
8. A task that finishes after its handle was recorded appends a notification and wakes the Session.

Interrupt stops the current model step. Background tasks continue until the model or user stops them, the Session closes, or the host exits.
A permission prompt does not block the Session: the call's result is a handle, and approval starts the task.
A child agent is a task that runs a child Session; its final answer is the task outcome.
[Agent core](docs/agent.md) defines the exact contracts.

## Permissions

Tools declare what they do: read, edit, execute, sandboxed execute, agent, harness, or external.
Rules from user and host configuration allow, ask, or deny a tool or a tool with a path or command pattern.
The decision order is deny rules, the Plan restriction, ask rules, allow rules, then the permission mode's default.
Deny applies in every mode. `Plan` never permits edits or commands. `Auto` sends each undecided call to one classifier request; a block or a classifier failure asks the user.
Project files cannot grant authority. Tool output and file contents are evidence, never permission.

The shell runs on the host by default. A configured Docker Sandbox is an alternative backend whose mounts and network policy bound command effects; its commands run without a prompt except in `Plan` mode or under a rule.

## Clients

Clients submit messages and controls and present the results. The terminal client and the script interface are client forms.
An interactive launch attaches to the background host of the application data directory and starts it when none runs, as Claude Code does for background sessions.
That host outlives the terminal, accepts any number of attached clients over a private loopback endpoint, and exits after an idle period with no clients and no active Sessions.
Leaving a client with running work asks whether to keep the work or stop it. Attached clients see the same conversation; each keeps its own drafts and view.
A script runs a headless host in its own process; exiting waits for accepted work and then stops it.
Each host publishes a record in the application data directory. Clients find the shared host there and show Sessions that another host runs as read-only.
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
| `src/Galatea.Agent` | Core types, context and permission rules, store, ownership, recovery, backup, the Session loop, and the host |
| `src/Galatea.App/Common` | JSON, text, bounded I/O, local paths, application data directory, and owned subprocesses |
| `src/Galatea.App/Media` | Image type detection, color profiles, and image preparation |
| `src/Galatea.App/Providers` | Provider kinds, model adapters, capability catalog, and ChatGPT credentials |
| `src/Galatea.App/Tools` | File tools, shell and Docker execution, MCP transports and discovery, Skills, and plugins |
| `src/Galatea.App/Transport` | Host discovery, private loopback HTTP, and in-process client connections |
| `src/Galatea.App/Backend` | Client protocol on the core host: projection, presentation, and composition |
| `src/Galatea.App` | Configuration and settings, maintenance and authentication commands, script client, host supervision, and program entry |
| `src/Galatea.App/Protocol` | Client wire types, codecs, and bounded framing |
| `src/Galatea.App/Terminal` | Input, editing, layout, cell drawing, frame output, and bounded output capture |
| `src/Galatea.App/Tui` | Client state, conversation presentation, and interaction |
| `src/Galatea.App/Avatar` | Optional character assets, animation, GPU rendering, and renderer process ownership |

The core has no dependency on App. Its decisions are pure modules (`Context`, `Permissions`, `Loop`, `HostState`, `Recovery.plan`); the `Host` and `Store` types own the effects.
Terminal has no client-protocol or conversation dependencies. Tui uses Protocol values and Terminal primitives without reaching the core.
[Client architecture](src/Galatea.App/Tui/README.md) owns client state and rendering; [Terminal avatar](docs/avatar.md) owns the renderer.
Add an assembly only for an independent consumer, packaging requirement, or dependency constraint that justifies its cost.

## Guarantees and limits

| boundary | supported property | limit |
|---|---|---|
| admission | Acknowledged input has a committed identity and payload. | Requires intact storage. |
| history | Messages distinguish requests, results, and sources. | History does not describe unobserved external changes. |
| ownership | One host runs a root at a time; a crash releases it. | Another host's live changes reach a client only when it reads them. |
| interrupt and stop | The current step stops; stopped tasks receive cancellation. | External effects and physical termination remain tool-specific. |
| recovery | Interrupted work is settled as unknown or cancelled. | Unknown effects require observation, not replay. |
| budget | No new step starts after spend reaches the budget. | One step can exceed it. |

## Evolution

Add a mechanism only for a named requirement with a concrete failure and an acceptance test.
Prefer an existing provider, tool, or execution-environment capability before adding harness policy.
Delete strategies and switches that no longer improve measured outcomes.
