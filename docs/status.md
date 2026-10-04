# Implementation status

This page records current implementation, verification evidence, and remaining gaps.
[Architecture](../ARCHITECTURE.md) and the subsystem documents define the contracts.
Git history records earlier changes.

## Implemented scope

| area | current implementation | contract |
|---|---|---|
| execution | Session, Input, Call, and Attempt records; concurrent tools; cancellation, recovery, and separate reply delivery | [Architecture](../ARCHITECTURE.md) |
| persistence | SQLite admission and result transactions, retained requests and content, bounded history, and paused backup restore | [Storage and backup](layout-and-config.md#store-and-backup) |
| scheduling | One owner coordinates recovery, dispatch, result commits, and shutdown; independent Sessions prepare instruction and notes files asynchronously | [Calls](../ARCHITECTURE.md#calls) |
| resource control | Root budgets shared with children, unknown-usage reservations, model and tool capacity, deadlines, retry limits, and bounded goal continuation allowances | [Budgets and limits](../ARCHITECTURE.md#budgets-and-limits) |
| context | Native history, recorded goal and notes presentations, compaction, recall, retention, and conservative token estimates | [Context and memory](memory.md) |
| providers | Responses, Messages, Chat Completions, and Codex HTTP/WebSocket adapters; native replay, visible reasoning, streaming, usage, images, and context-limit recovery | [Provider boundary](providers.md) |
| tools | Scoped files, version-checked patches, Docker Sandbox shell, installed Skills and supported plugin components, MCP, discovery, recall, timers, and configured checks | [Tool interface](tool-interface.md) |
| delegation and goals | Child Sessions, shared or copied workspaces, steering, deferred reports, native goal decisions, bounded continuation, and evidence-bound reviews | [Delegation](subagents.md) |
| clients | One shared backend per store, automatic startup and idle exit, local HTTP requests and NDJSON events, script relay, and the Protocol/Terminal-based TUI | [Protocol](client.md), [terminal interactions](terminal-client.md) |
| configuration | User configuration and data in the selected application directory; workspace model and reasoning defaults for new local Sessions | [Layout and configuration](layout-and-config.md) |

The store uses record format 2.
A fixed constraint in the metadata table and an exact schema comparison enforce this format.
Runtime rejects older formats before reading records or writing application data.
It does not migrate or reset them. Restart and backup recovery require the current format.

The scheduler retains returned results after commit failures, without repeating adapter I/O.
Queries include newly admitted database work and do not require scheduler ownership.
The context display reuses a prepared estimate.
It does not read instruction files or estimate newly pending input for each query.

Ended Sessions release context protection during retention; pending effects and delivery dependencies remain protected.
Deadline checks share one calculation across claiming, execution, delegation, and review.
MCP availability uses Session identity and permits only root Sessions.

Shutdown waits for preparation and Attempt workers before it releases adapters and the store.
An underlying operation can continue after its Attempt times out.
Runtime tracks its uncertain effect and occupied capacity separately.
The host cannot forcibly cancel synchronous file callbacks.

Durable shell requests cleanup when the [owning Session ends](shell.md#session-lifetime), independently of backend lifetime.
Real Docker termination remains unqualified, and ended Sessions cannot collect remaining output through model tools.

Startup loads configuration and acquires the store before it records abandoned Attempts.
It then activates providers and tools.
If configuration loading fails, startup does not reach the step that records abandoned Attempts.

The working model uses `goal_decide` to wait, complete, or fail a goal.
A natural response stop can trigger an automatic goal continuation.
It does not start an independent assessment or automatically run required checks.
Ordinary children follow separate [reporting rules](subagents.md#report), which can schedule checks before reporting.

Deterministic tests cover revisions, evidence checks, atomic decisions and continuations, waiting, cancellation, restart, and ordinary child reports.
These tests do not establish an improvement in task quality.

## Client architecture

### Shared communication and script interface

TUI and `open` share [App communication](../src/Galatea.App/Connection.fs) through local HTTP JSON requests and NDJSON events.
The backend publishes its endpoint and per-instance access key in private `backend.json` after recovery and listener startup.
Only the store owner publishes or removes discovery.
Clients validate ownership, permissions, and the loopback address before sending credentials.

All user requests use the fixed `operator`/`local` source.
Parent, child, Call, and Runtime sources retain their original attribution.
Clients supply explicit directories for new Sessions and preserve request content for redelivery.
The TUI receives a Protocol interface; App owns discovery, startup, HTTP, and script input.
`open` writes responses and events as JSONL and waits for pending responses at EOF.

Subscription registration, initial snapshots, and live events share one publication lock.
Queries and events carry versioned Session snapshots.
The terminal refreshes cached Sessions after reconnection, including ended Sessions, and marks interrupted provisional output as incomplete.
HTTP streams use keepalive lines and bounded writes.
Separate request and stream limits preserve request capacity during streaming.
Idle exit counts active requests and streams alongside pending execution.

Discovery permission tests run on Linux.
Windows and macOS discovery paths still require execution on those platforms.
Transport latency and resource use have no recorded benchmark.

### Terminal interaction

[ClientTransition](../src/Galatea.Tui/ClientTransition.fs) combines pure state, navigation, and presentation changes.
Effects control connections, processes, clipboard operations, and preference writes.
Terminal input and backend notifications enter one serialized host update path.
Rendering does not change the client snapshot.
[Galatea.Terminal](../src/Galatea.Terminal/README.md) supplies terminal primitives. The project does not depend on Hex1b.

The client retains drafts for each Session and supports admission recovery, conversation search, and file and diff browsers.
It also includes capability inspection, goal and budget controls, Settings, native clipboard helpers, and selectable transcript text.
Streaming, retained history, and confirmed content share stable entry identities.
Before it updates a view, the client checks each query or late effect against its request, Session, binding, or draft.

User `!` commands run as noninteractive local processes, separately from model-selected Docker shell calls.
Their standard input reaches EOF. They receive no PTY or controlling console.
Output is bounded. Sharing adds context without waking the model.

Process tests and client tests hosted in a PTY cover Linux glibc behavior.
The Windows detached-process path compiles, but has not passed acceptance on a Windows host.
The user-command path does not support macOS.

### Interaction limits and remaining work

The [terminal scope](terminal-client.md#scope) defines required workflows and optional extensions.
The table records current limits and remaining work within that scope.

| area | current boundary or remaining work |
|---|---|
| recovery feedback | Conditions retain operation and source identity, survive dismissal, and reject stale resolutions. Consistent ownership of local and global errors remains incomplete across surfaces. Recovery journeys still need real-terminal acceptance. |
| selection and copying | Transcript bodies, summaries, and diagnostic values have source-aware selection. Browser labels can remain controls. Consistent selection preservation across supported readers remains incomplete. |
| input hints | Composer and major actions use effective key bindings. Panel-local hints are optional. Discoverability and pending feedback for required actions still need acceptance. |
| paste | Bracketed paste remains literal and size-bounded. Ordinary key events carry no reliable paste identity. Timing-based detection and folded-paste editing are outside the required scope. |
| user shell sharing | Capture retains up to 128 KiB per stream. Sharing uses one text message with a 64 KiB limit, including its descriptive prefix. An oversized result stays local with a refusal notice. |
| content inspection | Text reads retain exact source and completeness. Binary or undecoded attachments show the latest loaded byte slice. Consistent completeness feedback across readers remains unqualified. |
| search | Backend recall matches decoded strings in retained history and surviving metadata. External content bodies and precise UI match locations remain outside verified coverage. |
| symbols and colors | Unicode/Simple symbols and color fallback are implemented. Some generated labels still contain Unicode punctuation. Contrast, glyph widths, and font fallback need acceptance in the selected terminal. |
| clipboard | Native clipboard helpers and operation ownership are implemented. Interoperability still needs a real copy-and-paste check on the selected environment. |
| accessibility | Keyboard operation has automated coverage. Real-terminal focus and readability still need acceptance. Screen-reader support requires qualification for each claimed combination. |
| complete journeys | Deterministic tests cover drafts, source inspection, browser return state, settings, interruption, and multiple clients. Setup, IME, and recovery still need real-window acceptance. |

### Terminal rendering

Completed entries reuse layout.
Safe streaming appends retain completed Markdown layout and reparse the changing tail.
Width changes still reflow loaded history.
Row aggregation grows with loaded content. Large tables can take time to prepare.
Unsafe Markdown appends can require the parser to process an entire entry again.

Selection traverses the selected range.
The glyph-cache budget does not limit loaded source text or all layout data.

The host queries terminal modes and restores their reported original values.
If reports are unavailable, it uses private mode save and restore.
If neither method is available, cleanup uses conventional defaults.
Preservation of earlier modes has not passed acceptance in that case.

Terminals that support color-change notifications can update their colors.
Other terminals retain startup colors.
Actual IME composition has not passed acceptance.

### Terminal performance limits

Deterministic tests cover input batching, bounded dispatcher work, combined output writes, and layout reuse.
The optional local acceptance probe measures selected workloads. It does not enforce a fixed latency budget.
Older measurements without a terminal window apply only to their recorded build and environment.
They do not establish current end-to-end latency. Responsiveness across different terminals still needs acceptance.

## Verification

The latest full `check` passed on 2026-10-04 for the working tree based on `24e4735`.
**889 cases passed: Core 16, Runtime 182, App 588, and Terminal 103.**
One Windows-specific discovery test was skipped on Linux.
This run covers MCP authority, deadlines, retention, snapshot recovery, and the shared local HTTP implementation.
HTTP tests cover discovery, startup races, stream ordering, independent capacity, response matching, redirection refusal, disconnection, and idle exit.
Script and PTY tests cover directory handling, EOF responses, unknown admission, and terminal interaction.
Output-failure tests verify cancellation of blocked sends and preservation of the original error.
The solution graph build had no warnings or errors.
Formatting, locked restore, dependency audit, and configured analyzer error gates passed.
Advisory analyzer warnings remained.

These tests use local fixtures.
They do not establish real-provider or Docker acceptance, or an improvement in task quality.

The documentation review on 2026-10-03 covered 27 English Markdown files and 24 local Chinese files.
It checked contracts against source and tests, and corrected differences in both languages.
Static checks covered local links, anchors, JSON examples, sentence length, and paragraph length.
These checks do not establish full STE dictionary compliance or product acceptance.

[AGENTS.md](../AGENTS.md) defines commands and CI checks.
`unit` runs unit lists. `full` runs integration and e2e lists.
`check` combines them with lint and the solution build.
Optional tools and records under ignored `eval/` are absent from a fresh checkout.
They are not solution or CI dependencies.

### Regression coverage

Goal regressions cover bounded automatic continuation, waiting, wake-up, and completion evidence.
They check that goal presentation supplies the objective without repeating it in continuation messages.
Result-window tests cover store reopening, deadline expiry, early delivery after new guidance, and duplicate prevention.
Model and tool Attempts share deadline handling.
Regressions cover goal revision changes, inherited limits, cancelled reconciliation, and physical operations that outlive their Attempts.
Evidence tests use the production goal-decision query.

Completion tests cover valid evidence outside the status display limit and rejection after applicable failures, unknown results, or evidence changes.
Scheduler tests cover idle Session filtering, new input, cancellation, future timers and retries, goal continuation, and child-report maintenance.

Review tests cover rejection of guidance from the producing Session.
Recall tests search decoded text across pages and retention changes.
Retention tests cover ended Sessions with and without summaries, while preserving unresolved actions and their source Inputs.
Compaction tests retain native envelopes across compaction, fallback, and restart.
They also check that an independent summary model does not change the size-comparison model or prevent ordinary work from resuming.

Persistence tests check that the new metadata survives serialization and reject records with missing fields.
Store-opening tests reject the previous record format without rewriting its data.

| boundary | evidence |
|---|---|
| Runtime and storage | [Runtime tests](../tests/Galatea.Runtime.Tests) cover admission, redelivery, concurrency, cancellation, budgets, recovery, compaction, retention, goals, checks, reviews, and backup. |
| Model protocols | [Provider tests](../tests/Galatea.App.Tests/ProviderTests.fs) and [Codex transport tests](../tests/Galatea.App.Tests/CodexTransportTests.fs) cover native pairing, replay, malformed output, usage, transport failures, and bounded credential refresh. |
| Backend lifecycle | [Host tests](../tests/Galatea.App.Tests/HostProcessTests.fs), [native tests](../tests/Galatea.App.Tests/NativeTests.fs), and [transport tests](../tests/Galatea.App.Tests/ClientTransportTests.fs) cover startup, multiple clients, disconnection, idle exit, failure, and shutdown. |
| Local HTTP | [Discovery tests](../tests/Galatea.App.Tests/BackendDiscoveryTests.fs), [HTTP tests](../tests/Galatea.App.Tests/HttpInputTests.fs), and [connection tests](../tests/Galatea.App.Tests/ConnectionTests.fs) cover private discovery, authentication, bounds, subscription, response matching, and independent request completion. |
| Client state and effects | [State tests](../tests/Galatea.App.Tests/ClientArchitectureStateTests.fs), [admission tests](../tests/Galatea.App.Tests/ClientAdmissionTests.fs), and [effect tests](../tests/Galatea.App.Tests/ClientEffectsTests.fs) cover ownership, interleavings, draft recovery, limits, and late results. |
| Terminal behavior | [Interaction tests](../tests/Galatea.App.Tests/TerminalInteractionTests.fs), [multiple-client tests](../tests/Galatea.App.Tests/MultiClientInteractionTests.fs), and [Terminal tests](../tests/Galatea.Terminal.Tests) exercise text, selection, layout, protocol events, and incremental frames. |
| Real client process | [Linux PTY tests](../tests/Galatea.App.Tests/TerminalPtyTests.fs) drive the actual TUI with fixtures. They establish exercised process and interaction behavior, not human visual acceptance. |

The [integrated Runtime test](../tests/Galatea.Runtime.Tests/IntegratedTests.fs) combines a retained large result, concurrent children, interrupted compaction, reopening, deferred reports, and a required final check.
The fixture retains content references and child identities.
It does not prove that a real model can rediscover all work from its request after recovery.

Optional local simulator and artifact runs use real adapters and tools with scripted model responses and independent artifact graders.
The simulator covers repeated messages, multiple Sessions, persistence, and native tool-result replay.
These runs verify the exercised execution path. They do not measure model capability.

### Live-provider evidence

Earlier authorized Responses runs used `gpt-6-luna` with low reasoning.
They exercised authentication, replies, usage, file edits, restart, and recall.
Local records are `eval/baselines/2026-09-23-live-luna.json` and `eval/baselines/2026-09-23-provider-fixes.json`.
They retain the initial failures: incorrect totals, budget exhaustion, and a code repair that did not compile.
Later success after added budget or compiler feedback does not turn those failures into passes.
A subsequent workflow with three messages, an edit, and a restart passed.

A live PTY run on 2026-09-25 completed two dialogue rounds and recovered replies and visible reasoning.
A separate file request paused at its budget limit before a final reply.
It was not a completed task pass.
These runs predate the current code. They do not establish reliability of all providers or of the current task loop.

## Outstanding acceptance

Prioritize the selected operating system, terminal, provider, and enabled execution environment.
The [required journeys](client-acceptance.md#real-terminal-acceptance) define local acceptance.
Broader compatibility and comparative performance work follow concrete support or performance requirements.

- Broad live-provider compatibility, reliability, cost, and latency, including
  the ChatGPT Lite endpoint, remain unqualified. Further paid runs require
  separate authorization and a concrete budget.
- Goal continuation and review strategies have not had a comparative task
  evaluation. Deterministic fixtures do not establish success-rate or cost gains.
- Docker deployment remains unqualified. Shell
  fixtures use real local processes with a test Docker CLI.
- Backend detachment and full integration checks were exercised on Linux.
  macOS and Windows have CI unit jobs but lack equivalent recorded process
  qualification.
- Startup, selection, scrolling, resize during streaming, IME,
  clipboard, colors, focus, and readability need human acceptance in the selected terminal.
  Screen-reader acceptance applies to each claimed combination.
  Synthetic renderings, frame replay, and PTY tests are separate evidence.

## Deployment limits

Project configuration accepts only `model` and `reasoning_effort` in the selected workspace.
The implementation does not search parent directories or provide project trust registries and hooks.
Projects cannot activate their own providers or tools.
Skills load from installed directories.
Plugin support covers only the components in the [tool contract](tool-interface.md).

Isolated delegation copies authorized files.
It is not a process sandbox and does not merge changes back automatically.
Galatea withholds the whole-workspace Docker shell because that adapter cannot enforce the copy's narrower scope.
Independent command execution needs a suitable execution boundary.

Media adapters send native images. Audio remains a retained reference.
Web and desktop clients are not implemented.
The host account owns the store. Its Sessions share retained content and workspace access within their configured scopes.
[Process and network boundary](sandbox.md) defines the deployment boundary.
