# Refactoring plan

Implement the new design in working increments, starting with one conversation
that can call a tool and reply. This plan defines the work order, replacement
boundaries, and acceptance criteria. [Implementation status](status.md) owns
progress and verification results; the linked design documents own behavior.

## Delivery approach

The first runtime replacement changes Core, Runtime, and App together. The
old Decision model and its callers cannot remain the execution path for the
new records. Work through that change on a development branch and integrate
at a buildable, tested checkpoint. Later phases extend the same loop.

Use a fresh store and configuration for development. An incompatible store
must fail without modification; creating a new store never deletes an old one.
Keep the previous implementation in Git, not behind a compatibility switch.
Port or remove affected callers, tests, and project entries with each change.
Preserve useful low-level code only when it builds and has tests under the new
boundary. Record temporarily unavailable integrations in status and reject
their configuration rather than silently substituting behavior.

Each phase may take several commits. Introduce configuration with its consumer
and update the operational documentation when the behavior becomes available.
Do not prebuild unused abstractions or require every later field in the first
schema. Schema changes during development need no migration layer.

## Sequence

| phase | deliverable | depends on |
|---|---|---|
| 0 | reproducible evaluation baseline | existing implementation |
| 1 | new records, store, and minimal model–tool loop | 0 |
| 2 | concurrent scheduling, controls, budgets, and recovery | 1 |
| 3 | native provider adapters | 2 |
| 4 | files, shell, Skills, and MCP on the new loop | 2; combine with 3 for task evaluation |
| 5 | compaction, notes, recall, retention, and backup | 3, 4 |
| 6 | ordinary delegation and durable timers | 2, 4, 5 |
| 7 | checks, reviews, and goal continuation | 3, 5, 6 |
| 8 | complete client protocol, terminal UI, and HTTP input | 2, 5, 7 |
| 9 | integrated qualification and final cleanup | 0–8 |

Provider and tool work can proceed independently after phase 2. Prototype the
TUI against a fake protocol server after phase 1; integrate it in phase 8.
Phases 5–7 extend recovery and retention tests as they introduce new records.
Do not postpone those tests to the final phase.

### 0. Establish the evaluation baseline

Create the task layout, runner, and result records under [Evaluation](evaluation.md).
Start with a repository edit, a file transformation, and a task involving
independent tool work. Add interruption and collaboration cases as their
implementations arrive. Tasks must have observable outputs and reproducible
fixtures; a fixed response from a fake model only verifies the harness.

Run the existing implementation against the applicable tasks and preserve its
revision, settings, fixture versions, and results. Record unsupported cases
separately. Use separately authorized live runs for capability comparisons;
their absence does not block deterministic implementation work.

**Acceptance:** another run can reproduce the fixture and grading procedure,
identify the tested revision, and distinguish failure, unsupported behavior,
and missing measurements. The same task can later evaluate the new loop
without keeping the old runtime in the product.

### 1. Replace the records and connect the smallest loop

Implement Session, Input, Call, Attempt, bounded content, neutral model items,
and pure admission and state rules in Core. Replace the store schema and
transaction APIs in Runtime. Derive tables and indexes from admission,
dispatch, history, and recovery queries. Persist the model request and
response, initial tool results, and reply delivery through those records.

Wire a scripted model, one deterministic tool, and replies through App. Create
`Galatea.Protocol` with bounded framing and the message, receipt, and
notification subset this loop uses over stdio. Use the final protocol shapes
from [Client](client.md), not a temporary wire format. Unsupported controls
return a problem until their phase implements them.

**Acceptance:** input → model → tool → model → reply runs from a fresh store.
An identical redelivery receives the original receipt; a conflicting request
identity is rejected. Tests verify transactional rollback, causal ordering,
and that external actions cannot run before their Call commits. Reopening a
quiescent store preserves the conversation. No whole-Decision decoder remains
on this path. Contracts: [Architecture](../ARCHITECTURE.md) and
[Tool interface](tool-interface.md).

### 2. Make execution interruptible and recoverable

Implement concurrent tool dispatch, exclusion keys, result windows, pending
results, and input admission while work runs. Add lifecycle and binding
controls, per-provider capacity, Attempt limits, budget reservation and usage,
and the applicable deadline handling. Keep streaming separate from commitment.

Exercise recovery with controlled interruptions before dispatch, after an
external effect, and before its result commits. Cover repeatable work,
at-most-once work, fingerprint mismatch, and evidence-based resolution.

**Acceptance:** independent tools overlap and conflicting work serializes.
New guidance is consumed on the next request. Cancellation prevents subsequent
task actions without erasing known effects or usage. Retry streams stay
separate, budget reservations cannot double-spend remaining capacity, and
unknown effects never become invented success or blind retries. Run these
cases through the real store and scheduler with deterministic adapters.
Contracts: [Calls and recovery](../ARCHITECTURE.md#calls),
[budgets](../ARCHITECTURE.md#budgets-and-limits), and
[result windows](tool-interface.md#result-window).

### 3. Port native provider adapters

Connect OpenAI Responses first, then ChatGPT/Codex transports, Anthropic
Messages, and Chat Completions. Reuse credential and transport code where it
fits. Replace Decision projection with native tool calls, neutral transcript
items, and preserved envelopes. Add capability-driven publication, streaming,
usage accounting, and operating instructions under [Providers](providers.md).

**Acceptance:** each adapter passes the shared fake-server conformance cases
applicable at this phase, including mixed text and tool output, partial and
malformed calls, duplicate identities, retries, and envelope replay. No adapter
reconstructs native tools as labeled history text. Phase 5 adds compaction-cut
conformance. Live checks qualify endpoint behavior separately from fixtures.

### 4. Port the tools used for real tasks

Connect the tool registry, bounded discovery, `status`, and content-reference
reads. Port local file tools with path authority and atomic version-check/write
coordination. Then connect the durable shell, Skills and supported plugin
components, and MCP transports through the common Call contract.

Keep existing sandbox and credential boundaries. Reuse bounded I/O, protocol
parsers, path checks, and shell-worker mechanisms where their behavior fits;
replace their old model and runtime bindings. Add command-based checks here
if needed for task grading; phase 7 connects them to goal requirements.

**Acceptance:** the agent can inspect and edit a fixture repository and run its
checks. Large results remain readable without workspace access to `store/`.
Tests cover stale overlapping patches, narrowed permissions, partial writes,
shell reconnection, MCP errors, and result-retention failure. Package loading
does not grant authority. Contracts: [Tools](tool-interface.md),
[Shell](shell.md), and [execution boundaries](sandbox.md).

### 5. Complete context and storage lifecycle

Implement request composition, recorded instruction and notes presentations,
file notes, token estimation, and compaction. Replace the old state-derived
memory and generated-view path. Add history and content recall, bounded
retention, and portable backup for the new store and notes.

**Acceptance:** a task continues across compaction and restart with native
call/result pairing intact. Tests cover oversized input, failed or cancelled
compaction, changed instructions, and provider envelope invalidation. Pending
work and required content survive cleanup; removed detail is unavailable,
never silently recreated. A restored store starts paused. A backup round trip
preserves notes and ledger references under the documented shell preconditions.
Contracts: [Memory](memory.md) and [backup](layout-and-config.md#store-and-backup).

### 6. Add delegation and timers

Replace scratch subagents with child Sessions on the same scheduler. Implement
briefs and their context presentation, inherited authority, progress,
steering, cancellation, final reports, and deferred delivery. Add durable
timers using the same pending-completion
rules. Extend retention and backup to protect undelivered reports and notices.

**Acceptance:** a parent can delegate independent tasks, receive results after
restart, and integrate their artifacts. Tests cover duplicate starts and
reports, nested authority narrowing, concurrent root-budget use, parent pause
and cancellation, and child deadlines. Waiting occupies no execution slot.
Ordinary children return without goal assessment; cancelled work cannot wake
the parent. Contracts: [Delegation](subagents.md) and
[deferred results](tool-interface.md#result-window).

### 7. Add verified goal continuation

Implement named executable checks and review children, then goal admission,
revision, context presentation, waiting, assessment, continuation, and terminal
outcomes. Refuse requirements with no configured check at admission. Bind
evidence to the checked output. Connect deadlines and no-progress limits to
the controls and budget accounting already tested in phase 2.

**Acceptance:** a goal can continue across restart, accept revised guidance,
wait for a child or user, and stop with an evidenced outcome. Tests prove that
failed, missing, stale, or unknown required checks cannot support success;
revision invalidates only the affected assessment; and recovery cannot
duplicate continuation. Failure and partial reports remain possible.
Publication still requires the action adapter's authority and preconditions.
Compare continuation and review strategies through the evaluation runner.
Contracts: [Goals](../ARCHITECTURE.md#goals) and
[Checks](tool-interface.md#checks).

### 8. Complete clients and input channels

Finish protocol controls and queries, the `serve` socket, connection recovery,
bounded output queues, and origin routing. Add the HTTP input adapter with
principal mapping and the same admission rules. It must not inherit the local
client's operator authority.

Implement the [client architecture](client.md#client-architecture) and
[interaction contract](client.md#screen) in this order:

1. Specify and test the [client operations](client.md#client-operation-boundary),
   including explicit child targets, retained-work discovery, workspace access,
   and settings. Define request schemas and codecs before exposing controls;
   verify target discrimination, pagination with live events, and mutation receipts.
2. Implement the [Hex1b conversation view](client.md#rendering), replacing the
   inline scrollback adapter with an application-owned viewport. Verify paged
   history, the specified text rendering and selection rules, resize, and view
   switching. Use the [interaction tests](client.md#tests) to qualify performance
   and real-terminal behavior before completing this phase.
3. Separate command parsing and formatting from state transitions. Implement
   Conversation and Work overview with structured data, persistent drafts,
   explicit targets, controls, and accurate failure states.
4. Add Workspace, file/Git previews, references, external editing, task creation,
   and settings. Validate the complete review-and-follow-up workflow.

Keep Runtime authoritative and each piece of editor state owned in one place.
Preserve `--request` and multiple independent clients. Keep interaction rules
independent of the terminal framework; extract a shared library only when another
client can use it. An embedded editor, Git write UI, and multi-pane monitoring
are outside this iteration.

**Acceptance:** protocol tests cover reconnect, duplicate requests, slow
clients, stale responses, and multiple Sessions. Test work in another directory,
child history and guidance, diff review, reference selection, external editing,
streaming while editing, cancellation, and reconnect from another window.
Complete the [real-terminal acceptance](client.md#tests); headless tests do not
establish usability. The TUI depends only on the protocol.

### 9. Qualify the complete implementation

Run the full deterministic suites and the task regressions against the
integrated system. Include a long task with large results, compaction,
concurrent children, interruption, recovery, and a required final check.
Verify backup/restore separately while deferred deliveries remain owed.
Compare capability, cost, and latency against the baseline on matching tasks
and budgets wherever live measurements are available.

**Acceptance:** the claimed feature set passes its contract tests, unexplained
regressions are resolved or explicitly documented, and required real-provider
and terminal checks have recorded results. Unsupported or untested cases stay
visible in status. Remove remaining obsolete modules, configuration, project
references, tests, and documentation; verify the quick start from clean data.
No migration shim, legacy loop, or unused TUI prototype remains in the product.

## Shared local executor follow-up

This follow-up builds on the client protocol work in phase 8. It adds shared
host ownership and lifetime behavior without replacing any phase acceptance.

### 1. Define the host and client contract

Set the single-executor-per-store rule, readiness handshake, lock ownership,
disconnect behavior, local working-directory source, and idle-exit conditions
in [Architecture](../ARCHITECTURE.md) and [Client](client.md). Keep
`serve` as the explicit foreground host and document its chosen persistence
behavior with the implementation.

### 2. Coordinate startup and executor lifetime

Make every local client connect to the current executor or start a candidate
under the existing exclusive store lock. Only the lock owner may clean a stale
socket. A losing candidate exits, and its client connects to the owner; startup
failure returns within a bounded wait. Apply idle exit only when no clients and
no runnable, running, future-retry, timer, or deferred work requiring execution
remain. A configured HTTP listener or explicit persistent hosting keeps the
executor alive.

### 3. Use the shared executor from local clients

Make the TUI and scripts auto-connect or start the shared host. Keep `open` as
a stdio JSON Lines client: plain lines become messages with that client's
selected Session and working directory, and EOF disconnects only the client.
`--request` reports admission without waiting for a reply. Preserve each new
Session's originating client directory, keep existing bindings, and never
automatically retry a mutation whose admission is unknown.

### 4. Qualify connection, work, and recovery races

**Acceptance:** regressions cover simultaneous client startup and an idle-exit
race with new work; a disconnected origin client while other clients and
authorized work continue; a future timer or retry surviving idle periods;
restore starting paused with no background Calls; separate working directories
for new Sessions while existing bindings remain stable; and reconnecting after
an uncertain receipt without duplicating the request. A timer is delivered
once, and no accepted work is lost at host shutdown.

## Verification at each checkpoint

Run the owning tests and the repository checks in [AGENTS.md](../AGENTS.md).
Integrating a phase requires the solution graph build and relevant unit,
integration, and e2e coverage. Model-facing changes also use the
[evaluation gate](evaluation.md#gate). Keep live-provider runs separately
authorized and do not substitute them for deterministic recovery tests.

Record implemented behavior and remaining limitations in status, with the
revision and meaningful verification evidence. Keep operational commands,
configuration, and examples accurate at that checkpoint. A passing fixture
does not turn an untested provider or terminal into a supported deployment.
