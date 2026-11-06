# Architecture

Galatea is a single-user harness for model requests, tools, conversation history, and optional persistent goals.
The model chooses its strategy and judges progress from available evidence.
The harness supplies execution, context, access checks, and user control.
[Implementation status](docs/status.md) records the differences between this design and the running code.

## System context

```mermaid
flowchart LR
    clients["Clients"] --> app["App operations"]
    app --> loop["Runtime: coordinate Sessions"]
    loop --> model["Model adapter"]
    model --> loop
    loop --> tools["Tool implementations"]
    tools --> loop
    loop <--> history["Saved conversation and tool results"]
    tools --> world["Files, processes, and services"]
    others["Other users and agents"] --> world
```

Clients submit operations and present results; TUI and scripts are client forms.

Runtime owns Session execution; interfaces own input and display.
One host owns the writable store for an application data directory.
Several TUI windows and script clients can use that host.
Other clients can use these same operations; implementing a WebUI is a separate feature.
Each authorized client can submit messages and controls to the same Session.
Runtime keeps one execution loop per Session.

Standalone mode runs Runtime and TUI or script handling in one foreground process.
Shared mode runs an explicitly started foreground host with clients connected through App's local interface.
Both modes use the same Runtime operations.
The application does not automatically detach a host or convert standalone mode into shared mode.

Tool authority comes from backend policy, process identity, and the execution environment.
App applies shared authorization to every tool; Runtime records decisions and atomically consumes invocation permission.
An isolated model request reviews actions by default; backend configuration can select user approval.
Explicit task grants can authorize reuse within an adapter's configured boundary. Children inherit grants without widening them.
[Tool authorization](docs/tool-interface.md#tool-authorization) defines scope, lifetime, review, and revocation.
Shell defaults to Docker Sandbox. Optional host execution requires separate approval before each launch or stdin delivery.
Docker mounts and network policy define a fixed scope; command arguments and tool approvals cannot expand it.
Explicit host requests use account-level execution outside Docker.
App executes the retained action without another model-issued tool call.
[Durable shell](docs/shell.md#host-execution) defines host execution scope.
Local transport access checks apply to connected clients; browser requests also require origin checks.
Direct in-process operations do not need connection credentials.
Other users, agents, and processes can change workspace files independently.
Galatea observes only information returned through its interfaces.
[Application interfaces](docs/client.md) defines connection, submission, and synchronization.

## Single-user ownership

One application data directory holds one user's Sessions and retained evidence.
A Session organizes conversation, context, settings, and execution; it is not a separate user or tenant.
All Sessions share retained history and content without per-Session read grants.
Reading another Session's evidence does not insert its conversation into active context or authorize control of its execution.
Separate application data directories separate stores; operating-system permissions protect them from other users.

Keep boundaries that control effects and preserve task correctness:

| boundary | purpose |
|---|---|
| Host connection | Prevent unrelated processes and browser origins from submitting user controls. |
| Execution environment | Limit filesystem, process, network, and external-service effects. |
| Session execution settings | Select tools for a task or child within the activated catalog. |
| Parent-child relation | Route messages, charge shared budgets, and cancel owned work. |
| Invocation and Goal revision | Reject stale results and decisions after guidance, cancellation, or a new run. |
| Retention and content validation | Bound storage and reads, verify exact bytes, and report missing evidence. |

These boundaries require no user registry, tenant IDs, history ownership table, or content-grant transfer protocol.
Session bindings contain no filesystem permissions.
App selects the command environment and supplies it to shell and file tools.
Tool adapters define arguments and results; the environment owns execution planning and resource policy checks.
User file operations follow host access rules independently of the selected Session's tools.
Child tool choices inherit the parent's current selection; environment and service policy enforce the effects of those tools.
Single-user operation still permits concurrent Sessions, clients, editors, and external processes.
Transactions, deduplication, bounded queues, and cancellation remain necessary for those concrete interactions.

## Application lifetime

Standalone application exit stops its Runtime and owned execution.
In shared mode, closing a TUI or script connection disconnects that client only.
The explicitly started foreground host runs until Quit agent or host termination.
Closing the last connected window does not silently change that policy.
Every interface shows whether it owns a standalone Runtime or connects to a shared host.

Stop work cancels the selected Session's run and open Goal.
All windows viewing that Session observe the resulting state.
Quit agent stops the host and all its Sessions, including child agents.
The interface states that scope before the user selects the action.
Switching views or Sessions changes navigation only.

Host shutdown refuses new work and prevents new model or tool dispatch.
Invalidate active runs, cancel owned requests and child agents, and terminate owned local process trees.
Within a bounded cleanup interval, save observations, history, and unfinished Goals.
Restore an owned terminal before exit.
Application exit suspends unfinished Goals; a new host requires explicit resume.

A forced kill or crash can bypass cleanup and final writes.
Remote operations can have effects after local cancellation.
Record unresolved effects as unknown when storage remains available.
Owned local processes require process-tree containment and platform-specific exit tests.

Identify owned processes with stable operating-system handles before signaling them.
Keep process ownership scoped to the operation or resource that created it.
Client disconnection does not prove that the host or its tools stopped.

Standalone scripts drain accepted work after EOF until completion, waiting for input, or a resource limit.
A standalone signal, broken output pipe, or explicit quit starts host shutdown.
Attached scripts disconnect after their input and response handling ends; accepted work remains with the explicit shared host.
[Application interfaces](docs/client.md#application-lifetime) defines script and terminal exit behavior.

## Design principles

- Keep one understandable execution loop per Session.
- Give the model ordinary tools and clear results.
- Persist facts needed for conversation continuity and diagnosis.
- Enforce configured authority at execution boundaries.
- Keep uncertainty visible when external effects cannot be established.
- Add coordination only for a demonstrated workflow or failure.

Planning, review strategy, delegation choices, and semantic completion judgments belong to the model.
Permissions, decoding bounds, cancellation routing, and resource limits belong to the harness.
Instructions cannot replace enforced permissions.
More capable models should require fewer built-in strategies and special execution paths.

## Records

A **Session** identifies a conversation, its execution settings, and its permitted external effects.
It contains an optional **Goal** and a reference to retained history.
A Goal records the objective and its current continuation status.

A **history entry** records a message, model response, tool invocation, observed result, or significant control change.
Entries retain identity, source, order, and available content references.
History records what happened in the Session.

Attachments and large results use separate storage when needed.
A **content object** is the stored bytes, not another task or service.
History entries can reference these objects for attachments or large tool results.
The content store can share identical saved bytes across references.
Its digest identifies those bytes, not their meaning or the current workspace version.
[Context and memory](docs/memory.md) owns context construction and retention.

The relationship is:

```text
Session
  context and execution settings
  Goal (optional)
  history reference
    history entries
      text and optional references to saved content
```

A completed child execution leaves its Session available for follow-up; explicit Session close ends that availability.
Parent and child messages retain their senders and enter subsequent model requests.
Ordinary agent messages do not start idle Sessions; authorized follow-ups can start fresh child execution.
[Delegation](docs/subagents.md) defines reporting, waiting, and cancellation boundaries.

A user message contains text and attachments.
The interface selects the Session; App records the message source in history.
A Goal is optional Session state, not a required property of every message.

Users work with Sessions, their history, and optional Goals.
Other terms describe data or execution within a Session:

| term | role | required distinction |
|---|---|---|
| Working directory | A Session setting used to resolve relative paths. | Directory selection does not grant file access. |
| Context | The information sent in a model request. | Retained history can contain more information. |
| Model request | One request to a provider and its response. | Tool execution happens outside the model request. |
| Current execution | The Session's activity until it stops or waits. | Cancellation must distinguish old work from newly authorized work. |
| Invocation record | A model or tool invocation with its observed execution facts. | A missing result does not establish success or failure. |
| Saved content | Exact bytes referenced by history. | Later file changes do not change saved observations. |

Internal code can call one model request a `model step` and current execution a `run`.
These terms do not require additional user objects or persistent task definitions.
Keep execution identity and cancellation state where old results can arrive after new work starts.
Process handles and pending tasks belong to the running host.

Use one invocation identity to associate its request, start, result, and usage observations.
Separate observation entries do not require an independent `Attempt` identity or lifecycle.
[Tool invocation lifecycle](docs/tool-interface.md#invocation-lifecycle) defines pairing, interruption, and retry boundaries.
Model requests, tool execution, and local message insertion retain their concrete paths.

## From input to result

1. Receive the user message for the current Session.
2. Append the message and its source to history before confirming receipt.
3. Send the current conversation with its instructions and tools to the model outside the storage transaction.
4. Append the completed response, usage, and valid tool requests.
5. Before each tool starts, check its current authority, cancellation state, and available capacity.
6. If these checks pass, execute the tool request.
7. Append the observed tool result to history.
8. Before the next model request, wait for every tool request from this response to have a saved initial result.
9. While the application remains open, continue for tool results, new input, or an active Goal.

The normal path appends messages, model responses, and tool results to the conversation.
Earlier conversation content remains unchanged until compaction is needed or explicitly requested.
The adapter sends that conversation in the provider's format.
It can send the full active conversation even when only the last entries are new.
Configuration changes affect subsequent requests without rewriting retained history.
[Context and memory](docs/memory.md#request) defines append order and context-size handling.

Compaction preserves working information for the next decision, with source references and necessary exact excerpts.
Runtime supplies current state from its records; summaries do not own Goals, authority, or live operation handles.
Compaction changes active context without rewriting retained history.

The Session separately points to an uncompressed conversation path.
Rewind and fork create successor paths that reference a fixed prefix of an earlier path.
Rewind changes the current Session's pointer; fork creates another Session with its own pointer.
Both rebuild context from selected records without replaying tools or restoring external resources.
[Conversation paths](docs/memory.md#conversation-paths) defines turn boundaries and execution isolation.

Each Session has one owner for state changes and at most one model request in flight.
Sessions within one host share bounded provider and tool capacity.
Tools from one response can execute concurrently within available capacity and adapter restrictions.
The model requests dependent actions in separate steps after it receives the prerequisite results.
Each tool result retains its call ID, regardless of completion order.
[Tool execution](docs/tool-interface.md#invocation-lifecycle) defines dispatch and result handling.

Long operations can return an explicit handle for later inspection, input, or cancellation.
The handle identifies that adapter's operation; it is not a generic deferred workflow.
The model decides when to inspect it.
Child messages can notify their parent through the same Session inbox.
Local delivery inserts messages directly; child admission reserves one bounded final notification.

Controls remain responsive while model and tool I/O is pending.
The interface displays text while the model generates it.
If generation stops before completion, the interface marks that text as incomplete.
Runtime saves the completed response before it executes the response's tool requests.
A malformed response cannot authorize a tool from incomplete arguments.
[Providers](docs/providers.md) and [Tools](docs/tool-interface.md) define these boundaries.

## Sessions

Session settings select a model, directory, and tools within host configuration.
A working directory is not a permission boundary.
The input source comes from the local interface or parent relation, never from message text.
Tool output and child messages retain their actual sources.

Users can edit and submit messages while the model generates a response or tools run.
New messages join the Session without replacing its Goal or cancelling current execution.
Runtime saves accepted messages for the next model request.
The interface distinguishes saved messages from messages included in a model request.

Accepted guidance is available at the next model boundary.
It also prevents a completion decision based on an older request from ending the Goal.
Configuration changes apply at a defined model boundary.
Tools recheck current authority before starting.

### Session ownership

Runtime owns Session state and execution; no UI connection owns the Session.
Acquire exclusive store ownership before starting a Runtime host.
Additional clients connect to the existing shared host instead of opening another writable Runtime for that directory.
A competing host must fail without taking over or terminating the existing host.

Runtime serializes accepted messages and controls for each Session.
Concurrent submissions receive a committed history order; each retains its request identity and source.
Goal edits use optimistic concurrency control with the client's observed revision.
Any authorized client can request cancellation or resume under the same Session rules.
Viewing the Session in another window does not create another execution loop.

Each client owns its draft, selection, and scroll position.
Clients receive shared Session updates and recover missed committed entries from history.
A disconnected client preserves unsent drafts and cannot claim that new input was accepted.
On host restart, restore saved state without automatically resuming work or replaying unknown actions.

### Goals

A Goal authorizes continued iteration for an objective.
It stores the objective, revision, status, and recorded reason for stopping or waiting.
Statuses are `active`, `waiting`, `completed`, `failed`, and `cancelled`.
Session pause and resource exhaustion suspend execution without reporting Goal completion.
Operation timeouts belong to execution settings; they do not schedule Goal failure.

Users set, revise, clear, or resume goals through explicit controls.
A parent can give a child an optional Goal within inherited authority.
The model can report waiting, completion, or failure through `goal_decide`.
It cannot silently replace the authorized objective.

The decision carries a reason and may cite retained observations from any Session in the same store.
The harness checks the Goal revision, run identity, and unread user or parent guidance before accepting it.
The decision must be the response's only tool request.
These checks reject stale or mixed decisions; they do not establish task correctness.

An active Goal continues after a natural model stop without a decision.
The host provides a short continuation instruction with its actual source.
This instruction does not become a new user request or durable work object.
Useful queued input joins that continuation instead of causing a duplicate model request.

Waiting suspends automatic continuation while the Goal remains open.
Accepted user guidance, authorized parent follow-ups, eligible child messages or final reports, and explicit resume can activate it again.
Before committing a waiting decision, check for eligible notifications not included in its originating request.
If any exist, continue with that input instead of entering wait.
Checking pending notifications and committing the wait share the Session state order.

The model judges whether the new information resolves the waiting reason.
The host does not interpret that reason as an executable dependency predicate.
Such notifications never clear an explicit pause, cancellation stop, restart suspension, or resource block.

Completion records the model's judgment and its stated evidence.
Tests and reviews remain ordinary tools selected by the model.
There is no mandatory completion candidate, automatic checker fan-out, or universal verified-success state.

A revision or cancellation invalidates pending decisions from the previous definition.
Resource limits bound continued execution and repeated failures.
At a limit, the Session reports the reason and preserves the Goal for user action.
Completing a Goal does not close a root conversation or grant publication authority.

### Session state

The host exposes whether the Session is running, idle, waiting, suspended, or closed, with a reason where needed.
This status is derived from the active run, queued input, controls, and Goal.
It is not another independently updated work lifecycle.

Pause prevents new model and tool dispatch; already started results can still be recorded.
Resume permits further execution under current authority and limits.
Cancel invalidates the active run, cancels its open Goal, and requests cancellation of owned operations.
Close additionally prevents new input; the baseline has no reopen operation for closed Sessions.

Apply messages and controls in committed Session order before authorizing further dispatch.
A cancellation stops dispatch from the old run even when earlier messages remain queued.
Preserve those messages as pending and identify the stop boundary in subsequent context.
Old queued messages, child notifications, and late results cannot restart that run.

| action or event | resulting behavior |
|---|---|
| Pause | Block new dispatch for the selected Session. Preserve its Goal and queued messages; already running operations may finish. |
| Message during explicit pause or restart suspension | Save it as pending. Require explicit Session resume before execution. |
| Cancel | Invalidate the run, cancel its open Goal and owned descendants, and retain pending messages without automatic dispatch. |
| New user message or authorized parent follow-up after Cancel | Permit a fresh run if no separate pause or resource block remains. Include retained pending guidance and the stop boundary. |
| Session resume | Clear the selected Session's explicit execution stop. Process pending work under current limits; do not reactivate a cancelled, failed, or completed Goal. |
| Set or explicitly reactivate a Goal | Record the objective with a new revision and active status; permit a fresh run. Preserve prior decisions and independent pause, restart, or resource blocks. |
| Resource limit reached | Preserve work and report the block. A new message or resume cannot bypass the limit. |
| Close | Cancel owned execution and reject new messages and controls except inspection. |

User messages and authorized parent follow-ups committed after Cancel follow the new-input rule.
Earlier messages remain held; ordinary agent messages do not authorize a fresh run.

Pause affects the selected Session; cancellation also affects owned descendants.
Session resume does not restart cancelled descendants or replay their external actions.
New-message admission still respects Session closure and parent cancellation.
Completed, failed, or cancelled Goals require explicit Goal reactivation for further automatic continuation.
Reuse the existing Goal update identity for its revision when it already uniquely identifies the current definition.

Late results can remain observations in history.
They cannot complete a newer Goal, replace a newer response, or start another step for the cancelled run.
Cancellation does not prove that a process stopped or an external effect was reversed.
Adapter handles retain uncertain cleanup state when necessary.

## Persistence and restart

SQLite stores Session settings, optional Goals, admission receipts, history, and content references.
One Runtime owns storage operations and short transactions.
Clients access history and content through that Runtime.
Publish content objects before committing their references.
The owner enforces storage limits across its Sessions.

Portable backup preserves retained history, content, configured notes, and available operation evidence, including unknown outcomes.
Historical uncertainty alone must not prevent backup.
Backup requires exclusive store ownership and a consistent copy of included local evidence.
If local writers cannot stop, refuse the snapshot and identify the active resource.
Record missing evidence explicitly; do not fabricate an external result.

Restore pauses Sessions and treats copied process handles as historical evidence, never as authority to signal or resume processes.
Backups exclude workspace files, remote service state, and running processes.
Remote operations can remain active after backup or restore.
[Implementation status](docs/status.md#runtime-and-storage) records backup and external-process limits.

The model uses active context, summaries, sandbox commands, and shared retained content reads.
A dedicated history-search model tool is not part of the baseline.

Model calls, tool I/O, content preparation, and binding validation run outside database transactions.
Message and binding commits reject preparation based on changed Session bindings.
Committed request receipts take precedence over preparation, so redelivery does not repeat external reads or validation.
Storage failures stop new dispatch rather than pretending that an outcome was recorded.

For an identical request identity and payload, redelivery returns the saved admission receipt.
Reuse with different content is rejected.
Admission idempotency is scoped to the store and authority boundary.
It does not imply deduplication at an external service.

Record an invocation before external execution and its observation afterward.
Interruption between those writes leaves an unknown outcome.
On host restart, preserve that uncertainty and suspend interrupted execution for explicit resume.
Resume rebuilds context and observes current conditions; it does not replay unfinished tools automatically.

Queued tools that never started receive refusal results after restart.
These results preserve native pairing without inventing an execution.

Provider transport retries and tool-specific idempotency remain adapter concerns.
Automatic retries require a concrete contract that permits them.
A user can supply a new observation or request another action.
Such input retains its source and cannot rewrite an unknown external result as a confirmed tool return.

The storage owner coordinates content retention and backup with active references.
Restore and schema changes require the Runtime host to stop and release store ownership.
[Layout and configuration](docs/layout-and-config.md#store-and-backup) describes executable storage commands.

## Shared environments

Observation is local and time-dependent.
A file hash can identify bytes that were read; it cannot identify every intervening writer.
An exit code describes one process observation, not the correctness of the user's task.
Reading several files does not establish an atomic workspace snapshot.

Sandbox commands observe current files and implement any required edit preconditions.
[Workspace access](docs/tool-interface.md#workspace-access-and-retained-content) defines the boundary and retained content reads.
Only underlying atomic conditional writes or cooperating writers can provide stronger exclusion.
A local patch lock does not constrain user editors, shell commands, or other backends.
External changes can occur after any successful check.

The harness records useful source, range, version, and time information when available.
The model uses fresh observations before decisions that depend on changing resources.
Later file changes do not rewrite earlier history or saved content.
The model learns about detected changes through new observations, including tool results and user messages.

The baseline loop does not scan previously read files before every model request.
Global file monitoring, distributed locking, and workspace ownership services are not baseline requirements.
An interface can add file watching when a concrete workflow needs live updates.
An interface notification alone does not add information to model context.

## Budgets and limits

Bound model output, tool output, queued input, concurrent operations, and retained content.
Keep usage reservations for requests whose costs remain unknown.
Children share the configured parent resource ceiling rather than multiplying it.
Tool-specific deadlines and process limits remain explicit.
Provider and tool concurrency limits apply per host.
Independent hosts do not imply a shared machine-wide concurrency or spending limit.

A local budget limits further admission using estimates and reported usage.
It is not an exact provider billing cap.
Physical limits require operating-system, container, or remote-service enforcement.
Exhaustion suspends execution and reports the limiting resource.

Each provider and tool capacity pool serves eligible Sessions in round-robin order.
Each visit starts at most one eligible request; requests within a Session retain admission order when their resource permits dispatch.
Skip temporarily blocked Sessions and adapters without holding an execution slot for them.
Children participate as Sessions and still share the parent's budget ceiling.

An invocation keeps its execution slot until its adapter returns or its unfinished physical task terminates.
A returned long-operation handle releases the invocation slot; the underlying process retains its separate resource allowance.
Inspection, input, and termination calls do not acquire another allowance for that existing process.
[Long operations](docs/tool-interface.md#long-operations) defines these release conditions.

Round-robin admission does not preempt long operations or guarantee equal execution time.
Controls and message admission do not wait for a model or tool execution slot.
Use bounded in-memory queues; restart rebuilds eligible work only after explicit resume.

## Responsibilities and dependencies

App and Runtime are the production assemblies.
Core belongs to Runtime; Protocol, Terminal, Tui, and Avatar belong to App.
Compile-time dependencies point inward:

```text
Galatea.App -> Galatea.Runtime
App.Tui -> App.Protocol
App.Tui -> App.Terminal
App.Tui -> App.Avatar
Runtime execution -> Runtime.Core
```

| source path | responsibility |
|---|---|
| `src/Galatea.Runtime/Core` | Semantic types, native item validation, pure rules, and model-context construction |
| `src/Galatea.Runtime` | Session execution, Goal policy, persistence, admission, capacity, scheduling, recovery, history, retention, and backup |
| `src/Galatea.App` | Configuration, providers, credentials, tools, packages, processes, networks, host lifetime, and client operations |
| `src/Galatea.App/Protocol` | Client wire types, codecs, and bounded framing |
| `src/Galatea.App/Terminal` | Input, editing, layout, cell drawing, frame output, and local process primitives |
| `src/Galatea.App/Tui` | Client state, conversation presentation, and interaction |
| `src/Galatea.App/Avatar` | Optional character assets, animation, GPU rendering, and renderer process ownership |

Terminal has no Runtime, client-protocol, or conversation dependencies.
Tui uses injected App operations, Protocol values, and Terminal primitives without accessing Runtime execution or persistence.
[Client architecture](docs/client-architecture.md) owns client state and rendering contracts; [Terminal avatar](docs/avatar.md) owns renderer contracts.
Introduce another assembly only for an independent consumer, packaging requirement, or dependency constraint that justifies its cost.

App supplies Runtime's provider and tool operations through dependency injection.
These operations return typed observations and accept cancellation.
[Tool operation design](docs/tool-interface.md#operation-design) defines when a separate operation and its resource contract are justified.
Standalone clients call App operations directly; attached clients reach the same operations through the local transport.

## Guarantees and limits

| boundary | supported property | limit |
|---|---|---|
| admission | Acknowledged input has a committed identity and payload. | Requires intact storage and the same authority boundary. |
| history | Retained records distinguish requests, observations, and sources. | History does not describe unobserved external changes. |
| child messages | Local insertion and deduplication share a transaction. | Acceptance does not guarantee eventual model consumption. |
| application exit | New dispatch stops and owned work enters cleanup. | Forced termination can bypass cleanup; remote effects can remain unknown. |
| cancellation | Old runs cannot schedule new work or settle newer goals. | External effects and physical termination remain tool-specific. |
| Goal completion | A current decision and its reason are recorded. | This is not a proof of correctness or enduring validity. |
| file edits | Available preconditions and detected conflicts are reported. | External writers can bypass local coordination. |
| restart | History and goals survive compatible storage recovery. | Unknown actions require observation, not blind replay. |

## Evolution

Add a mechanism only for a named requirement with a concrete failure and acceptance test.
Prefer an existing provider, tool, or execution environment capability before adding harness policy.
Evaluate new model versions with simpler prompts and fewer special paths.
Delete strategies and switches that no longer improve measured task outcomes.

[Evaluation](docs/evaluation.md) defines task comparisons and boundary tests.
[Implementation status](docs/status.md) records compatibility limits, implementation gaps, and verification boundaries.
