# Architecture

Galatea is a single-user harness around a language model. The model chooses its strategy and judges progress; the harness owns conversation state, context limits, tool execution, permissions, and user control.

See [Implementation status](docs/status.md) where running code differs from this design.

## Derivation

Every core mechanism traces to one of four facts and prevents a concrete failure. Mechanisms that do not belong outside the core.

| fact | consequence |
|---|---|
| F1. The model is a stateless function with a finite context window, metered calls, and untrusted inputs. | The harness owns the conversation, bounds context, tracks spend, and gates effects. |
| F2. Only the harness acts; many side effects are irreversible and partly unobservable. | Record intent before acting and the result afterward. Never replay an effect automatically. |
| F3. The user holds authority and has limited attention. | Allow interruption at any time; reduce prompt fatigue with permission rules and `Auto` mode. |
| F4. Processes crash, networks fail, and external state drifts independently. | Persist every turn and task. Recover interrupted effects as unknown; retry only unstarted requests. |

Product features that build on these facts—the terminal client, avatar, shared hosts, MCP, Skills, and specific providers—stay outside the core and depend on it, never the reverse.

## Storage and compute

```text
+-------------------------------------+     +---------------------------------+
| Interactive Client (TUI, N windows) |     | One-shot Print Client (-p)      |
|  MVU: Tui -> Terminal               |     |  Text, JSON, or NDJSON output   |
|  Local: drafts, scroll, selection   |     +----------------+----------------+
|  Optional: Avatar -> GPU Worker     |                      |
|            (wgpu over Unix IPC)     |                      |
+------------------+------------------+                      |
                   | host.sock (UTF-8 NDJSON)                | host.sock (UTF-8 NDJSON)
                   v                                         v
+=============================================================================+
|  GALATEA HOST  (1 instance per GALATEA_HOME, guarded by OS file lock)       |
|                                                                             |
|  +-----------------------------------------------------------------------+  |
|  | App.Backend (AgentService, Projection, Presentation, Composition)     |  |
|  +-----------------------------------+-----------------------------------+  |
|                                      |                                      |
|  +-----------------------------------v-----------------------------------+  |
|  | Galatea.Agent Core  (Stateless compute: live handles & session loops) |  |
|  |   Host <-> Loop / Context / Permissions / Classifier / Recovery       |  |
|  +---------------+-------------------+-------------------+---------------+  |
|                  |                   |                   |                  |
|  +---------------v---------------+   |   +---------------v---------------+  |
|  | App.Providers (ModelAdapter)  |   |   | App.Tools & Hook Decorators   |  |
|  |  anthropic / openai /         |   |   |  read, edit, write, web_fetch |  |
|  |  openai-compat / chatgpt      |   |   |  shell (Sandbox), MCP, Skills |  |
|  +---------------+---------------+   |   +---------------+---------------+  |
+==================|===================|===================|==================+
                   | HTTPS Stream      | Store (R/W WAL)   | Subprocess / FS
                   v                   |                   v
      +-------------------------+      |      +-------------------------+
      | External Model APIs     |      |      | Workspace & OS Sandbox  |
      +-------------------------+      |      | (bubblewrap / Seatbelt) |
                                       |      +-------------------------+
                                       v
+=============================================================================+
|  STORAGE  (Single Source of Truth, survives host crash or exit)             |
|   - agent/agent.sqlite (WAL, split R/W conns, schema v2):                   |
|       sessions, messages, tasks, trigram search index                       |
|   - agent/channels.sqlite (WAL, schema v3):                                 |
|       rooms, members, messages, deliveries, session_profiles                |
|   - agent/sessions/<id>/: attachments, saved results, task output files     |
+=============================================================================+
```

Storage holds everything needed to continue a Session: settings, messages, task records, task outputs, and spend. It holds no policy. The host holds only live handles (model streams, subprocesses, sockets, cancellation tokens) and loses them on exit or crash while storage remains authoritative.

One host serves each application data directory, guarded by an OS file lock that the kernel releases on process exit. On startup, the host recovers flagged Sessions once: running tasks become `Unknown`, waiting or pending tasks become `Cancelled`, and no effect is replayed.

## Model

```text
Session (settings, spend, budget)
   |
   +--> head ---> [M4: assistant] --parent--> [M3: tool] --parent--> [M2] --> [M1]
                                                  ^
Fork (new Session) ---------> [M5': new branch] --+
Rewind (move head) ---------> moves head back to an earlier message (no replay)

Task lifecycle & crash recovery (never auto-replay effects):
   pending / waiting ----(host crash & restart)----> cancelled
   running           ----(host crash & restart)----> unknown (report to model)
```

A **Session** is one conversation with its settings; a child Session belongs to its parent and shares its root. A **message** is user or agent input, an assistant turn, a tool result, a compaction summary, or a harness notice.

Messages form a parent-linked tree. The Session points to its `head`, and the active conversation is the walk from `head` back to the latest summary. Rewind moves `head` to an earlier message; fork creates a new Session rooted at that prefix. Neither replays tools.

A **task** represents one tool invocation or child agent, recording its call, permission state, output file, and outcome. Session display state (`idle`, `running`, `waiting`, or `closed`) is derived on demand and never stored.

## Collaboration

A **profile** is a reusable role template, while each root Session owns its own model context, working directory, tool set, and private child tree. Hub-and-spoke coding delegation runs directly in a root Session through child agents (`agent` and `agent_send`). A **room** is a separate append-only timeline shared by one or more root Sessions—either existing root Sessions (including across separate working directories while keeping each Session's sandbox isolated) or inline agents created directly with the room (with `chat_only` roles defaulting to `tools: []`, `raw_prompt: true`, and no required working directory). Each membership gets a stable `MemberId`.

The App owns the room database (`channels.sqlite`, schema v3; opening a v1 or v2 store drops legacy channel tables before creating v3 room tables while preserving `session_profiles`, and unknown future versions are rejected) and drives member turns against the Host's actual isolated-admission state (`Ready`, `Busy`, `OrdinaryQueued`, or `Unavailable`). Cross-store inline creation records a per-Session staging marker cleared atomically on room commit and discarded on failure or startup recovery. Each Session runs at most one room turn at a time, advancing its internal read watermark once the isolated input attaches in `agent.sqlite` and deferring later private input until that turn settles.

Message visibility is separate from wakes. Rooms support two pacing modes: **Mention** (technical roundtable, where `auto` posts wake explicit `@handle` or `@all` targets, `note_only` posts record without waking, and `room_send` wakes specific `MemberId`s or handles; prose `@mentions` from agents never implicitly trigger wakes) and **Banter** (sequential roleplay/chitchat, where `auto` posts or `continue` schedule 1–2 eligible characters strictly one in-flight wake at a time per room so each sees the previous reply, rendered in clean script format). Pending room deliveries persist with stable input `MessageId`s so startup recovery checks `agent.sqlite` attachment without replaying external side effects. See [Rooms](docs/client.md#rooms) for wire operations and isolation rules.

## Loop

Each Session has at most one model step in flight while tasks run asynchronously in the background.

```text
Wake
  |
  v
Finish any suspended tool turn
  |                       |
  | ready                 | still awaiting user or approved tool
  v                       v
Attach queued input      Park
  |
  v
Check budget -> Build context -> Stream and persist assistant turn
  |
  +-- no calls --> Stop hook may request another turn
  |
  +-- calls --> Check authority and run admissible batches
                  |
                  +-- user decision needed --> Park until settlement
                  |
                  +-- all answers available --> Commit paired results, then continue or yield
```

1. New input, a background task notification, or a prompt answer wakes the Session.
2. The loop first settles any suspended tool turn. An approval queues its call for execution. The loop commits one paired result per call in the original order once every answer is available, then attaches queued input.
3. The loop checks the token budget and builds a model request from the active branch, frozen Session settings and instructions, and ordered tool specs. It compacts history near the context limit.
4. The provider streams one turn. Unstarted rate-limit and overload failures retry with bounded backoff.
5. The host persists the assistant turn before executing anything. It checks each call and runs the admissible calls in batches. Commands and agents admitted for background work may return a handle and publish a later notification.
6. A suspended turn releases the model loop while its task records remain visible to clients. An interrupt cancels its open prompts and approved calls. Tasks that returned a background handle keep running. A tool can request that the Session yield after the host commits all of the turn's tool results. A natural root turn can trigger the Stop hook before going idle.

Child agents are persistent Sessions. By default they inherit the parent's working directory with read-only tools, `web_fetch`, and an offline read-only shell (without nested child delegation at the default depth limit of 1). A parent with write authority can delegate a separately prepared subdirectory and confine local writes to that copy. Child shells use the offline OS policy in both cases. Clients can follow live output and send further input. [Delegation](docs/agent.md#delegation) defines the binding and permission rules.

Microcompaction pins its cutoff in memory to preserve the model request prefix across steps, leaving placeholders that point to original SQLite message IDs for read-only inspection via [`session_query`](docs/agent.md#session-query). [Agent core](docs/agent.md) defines the exact contracts.

## Permissions

Tools declare their kind and target. A command target carries its execution scope through permission review. The built-in shell emits offline sandbox, network-enabled sandbox, or—for root Sessions when `permissions.allow_unsandboxed` is enabled—unsandboxed host command targets. Static deny rules apply in every mode. In `Plan`, edits and shell targets outside the offline sandbox are denied, writable child delegation is refused, and external tools always require one-time approval. `Bypass` allows every call that passes deny rules and the tool's own boundary. In `Auto`, `Ask`, and `Plan`, explicit ask and allow rules apply before the mode default.

`Auto` and `Ask` allow in-scope file operations and offline sandboxed shell calls by default. Outside that scope, `Auto` runs the model classifier and falls back to the user on a block or failure, whereas `Ask` prompts the user directly. Project files can never grant authority.

The App resolves named providers and snapshots the chosen main binding and permission mode when creating a Session. Existing Sessions keep their bindings until an explicit bind. SQLite stores optional Session instructions with these settings. The instruction prefix incorporates that text independently of the message path, so both compaction and recovery preserve it. Forks and children inherit their source settings.

The App owns the validated configuration snapshot. A settings write replaces one or more complete sections atomically using the file's content version. Later operations resolve the latest classifier, permission rules, shell environment settings, and hooks from that snapshot. The host mounts external services at startup and can reload the tool catalog while clients remain connected. It validates replacements before swapping them and releases retired connections after admitted work drains.

## Clients

Clients submit messages and controls and render results. Both the interactive terminal client and the one-shot print client speak the same [client protocol](docs/client.md).

An interactive launch attaches to the background host for the data directory over a private Unix socket, starting it if needed. That host accepts a bounded number of concurrent clients and exits once all admitted clients disconnect and all active Sessions, unfinished tasks, and channel work have drained (with an initial startup grace period for the first connection). Leaving a client while work is running asks whether to keep it running or stop it. Attached clients share Session state and live notifications while keeping their own drafts, selections, and scroll positions. A one-shot print client attaches to that same host and disconnects when its turn settles.

## Persistence and recovery

SQLite in WAL mode stores Sessions, messages (plus a trigram search index), and tasks; large files live under each Session's directory. User messages commit before confirmation, with client message IDs making redelivery idempotent. Nothing is deleted automatically until explicit deletion. Backup and restore require no host to have the store open.

Every task is recorded before execution and settled on completion. A crash between those writes leaves an `Unknown` outcome that recovery reports to the model instead of replaying, and late results cannot overwrite a settled outcome.

## Spend and limits

Budgets are post-hoc: once recorded spend reaches the budget, no new step starts, though one in-flight step can overshoot. Child spend charges the root Session. Spend is an accounting estimate rather than an exact provider invoice. Fixed bounds protect memory, context, processes, and client queues.

## Responsibilities and dependencies

`Galatea.Agent` is the core; `Galatea.App` supplies providers, tools, configuration, transports, and clients. Compile-time dependencies point strictly inward:

```text
+-----------------------------------------------------------------------------+
| Galatea.App  (CLI entry, adapters, transports, protocol, UI)                |
|                                                                             |
|  +-----------------------------------------------------------------------+  |
|  | Program / Supervisor / Config / PrintClient / Maintenance            |  |
|  +--------------+----------------------------------------+---------------+  |
|                 |                                        |                  |
|                 v                                        v                  |
|  +-----------------------------+         +-------------------------------+  |
|  | App.Tui (MVU state & views) |         | Backend (AgentBackend,        |  |
|  |    |         |          |   |         |  Projection, Composition)     |  |
|  |    v         v          |   |         |    |          |           |   |  |
|  | Terminal   Avatar       |   |         |    v          v           v   |  |
|  | (generic)  (wgpu)       |   |         | Transport  Providers    Tools |  |
|  +-------------------------|---+         +----|----------+-----------|---+  |
|                            |                  |          |           |      |
|                            v                  v          |           |      |
|             +------------------------------------+       |           |      |
|             | App.Protocol (wire types & codecs) |       |           |      |
|             +------------------------------------+       |           |      |
|               (Tui has no dependency on Agent)           |           |      |
+----------------------------------------------------------|-----------|------+
                            compile-time dep (inward only) v           v
+-----------------------------------------------------------------------------+
| Galatea.Agent  (Core engine, zero dependency on App)                        |
|  Pure logic : Types, Context, Permissions, Transcript, Classifier,          |
|               HostState, Loop, SessionHistory, Recovery.plan                |
|  Effects    : Host (runtime loops/handles), Store (SQLite WAL), Backup      |
+-----------------------------------------------------------------------------+
```

| source path | responsibility |
|---|---|
| `src/Galatea.Agent` | Core types, context and permission rules, store, recovery, backup, Session loop, and host |
| `src/Galatea.App/Common` | JSON, text, bounded I/O and line framing, local paths, data directory, and subprocesses |
| `src/Galatea.App/Media` | Image detection and preparation |
| `src/Galatea.App/Providers` | Provider kinds, model adapters, capability catalog, and ChatGPT OAuth credentials |
| `src/Galatea.App/Tools` | File tools, `web_fetch`, sandboxed shell, lifecycle hooks, MCP mounts, and Skills |
| `src/Galatea.App/Transport` | Host discovery, Unix socket NDJSON, and client transport boundaries |
| `src/Galatea.App/Backend` | Profiles, channel persistence and routing, and client projection on the core host |
| `src/Galatea.App` | Configuration, settings, maintenance, auth commands, print client, host supervision, and CLI entry |
| `src/Galatea.App/Protocol` | Client wire types and JSON codecs |
| `src/Galatea.App/Terminal` | Input decoding, editing, layout, cell drawing, and differential frame output |
| `src/Galatea.App/Tui` | MVU client state, conversation presentation, panels, and bounded subprocess output capture |
| `src/Galatea.App/Avatar` | Optional PMX assets, animation, GPU rendering, and renderer worker ownership |

App delegates MCP wire handling to `ModelContextProtocol.Core` and ChatGPT OIDC JWT verification to `Microsoft.IdentityModel.JsonWebTokens`, while owning mount config, resource bounds, and ChatGPT registration checks.

`Galatea.Agent` has no dependency on App: its decisions live in pure modules (`Context`, `Permissions`, `Loop`, `HostState`, `Recovery.plan`), while `Host` coordinates effects and `Store` owns SQLite transactions. Host modules handle tool admission and execution, model retries, and history reads in compile order. Session lineage distinguishes root selectors from child workspace authority. `Terminal` has no protocol or conversation dependencies. `Tui` uses `Protocol`, `Terminal`, and `Avatar` without reaching `Galatea.Agent`. See [TUI architecture](docs/tui-architecture.md) and [Avatar architecture](docs/avatar-architecture.md).

### Startup path

`Program` routes CLI commands and owns foreground shutdown signals. Interactive launches, `attach`, `-p`, `list`, and `delete` find or start the background host via `Supervisor` (`Galatea.App.Transport`) and attach over `SocketClientConnection`. `host` runs `AgentBackend.start` over `SocketInput` under `supervisor.lock`. `AgentBackend` loads config, wires providers and tools through `Composition`, opens `Store`, runs startup recovery, and serves requests via `AgentService`, `BackendProjection`, and `BackendPresentation`. See `src/Galatea.App/Galatea.App.fsproj` for compile order.

## Guarantees and limits

| boundary | guarantee | limit |
|---|---|---|
| admission | Confirmed input has a committed ID and payload. | Requires intact storage. |
| history | Messages distinguish requests, results, and sources. | Does not capture unobserved external changes. |
| host lifetime | One host per data directory; crash releases lock and startup settles interrupted work. | Clients must reconnect after host restart. |
| interrupt and stop | Active model step stops; stopped tasks receive cancellation. | Physical termination of external effects is tool-specific. |
| recovery | Interrupted work settles as `Unknown` or `Cancelled`. | Unknown effects require observation, not replay. |
| budget | No new step starts once spend reaches the budget. | One step can overshoot. |

## Evolution

Add mechanisms only for concrete requirements backed by a named failure mode and acceptance test. Prefer existing provider, tool, or OS capabilities over new harness policy, and delete strategies that no longer improve measured outcomes.
